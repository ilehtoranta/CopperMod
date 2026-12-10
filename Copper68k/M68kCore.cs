/*
 * Copyright (C) 2026 Ilkka Lehtoranta
 * SPDX-License-Identifier: MIT
 */

using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Copper68k
{
    /// <summary>
    /// Operand sizes used by 68k integer instructions and bus accesses.
    /// </summary>
    public enum M68kOperandSize
    {
        /// <summary>
        /// An 8-bit operand.
        /// </summary>
        Byte = 1,

        /// <summary>
        /// A 16-bit operand.
        /// </summary>
        Word = 2,

        /// <summary>
        /// A 32-bit operand.
        /// </summary>
        Long = 4
    }

    /// <summary>
    /// CPU models exposed by the Copper68k factory.
    /// </summary>
    public enum M68kCpuModel
    {
        /// <summary>
        /// Motorola MC68000-compatible execution.
        /// </summary>
        M68000 = 0,

        /// <summary>
        /// Motorola MC68010-compatible execution.
        /// </summary>
        M68010 = 10,

        /// <summary>
        /// Motorola MC68020-compatible execution.
        /// </summary>
        M68020 = 1,

        /// <summary>
        /// Motorola 68EC020-compatible execution with a 24-bit external address bus.
        /// </summary>
        M68EC020 = 11,

        /// <summary>
        /// Motorola MC68030-compatible execution.
        /// </summary>
        M68030 = 2,

        /// <summary>
        /// Motorola MC68040-compatible execution.
        /// </summary>
        M68040 = 3,

        /// <summary>Experimental MC68060 integer execution. FPU arithmetic and enabled MMU
        /// operation remain explicitly unsupported.</summary>
        M68060 = 4
    }

    /// <summary>
    /// Bus interface used by Copper68k cores to access memory, devices, and host traps.
    /// </summary>
    /// <remarks>
    /// Bus implementations receive the current CPU cycle by reference and may advance it to model
    /// memory wait states or device latency. Multi-byte values are transferred in 68k big-endian order.
    /// </remarks>
    public interface IM68kBus
    {
        /// <summary>
        /// Reads one byte from the emulated bus.
        /// </summary>
        /// <param name="address">The 32-bit CPU address.</param>
        /// <param name="cycle">The current CPU cycle, which the bus may advance.</param>
        /// <param name="accessKind">The reason for the bus access.</param>
        /// <returns>The byte read from the bus.</returns>
        byte ReadByte(uint address, ref long cycle, M68kBusAccessKind accessKind);

        /// <summary>
        /// Reads one 16-bit big-endian word from the emulated bus.
        /// </summary>
        /// <param name="address">The 32-bit CPU address.</param>
        /// <param name="cycle">The current CPU cycle, which the bus may advance.</param>
        /// <param name="accessKind">The reason for the bus access.</param>
        /// <returns>The word read from the bus.</returns>
        ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind accessKind);

        /// <summary>
        /// Reads one 32-bit big-endian long word from the emulated bus.
        /// </summary>
        /// <param name="address">The 32-bit CPU address.</param>
        /// <param name="cycle">The current CPU cycle, which the bus may advance.</param>
        /// <param name="accessKind">The reason for the bus access.</param>
        /// <returns>The long word read from the bus.</returns>
        uint ReadLong(uint address, ref long cycle, M68kBusAccessKind accessKind);

        /// <summary>
        /// Writes one byte to the emulated bus.
        /// </summary>
        /// <param name="address">The 32-bit CPU address.</param>
        /// <param name="value">The byte to write.</param>
        /// <param name="cycle">The current CPU cycle, which the bus may advance.</param>
        /// <param name="accessKind">The reason for the bus access.</param>
        void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind accessKind);

        /// <summary>
        /// Writes one 16-bit big-endian word to the emulated bus.
        /// </summary>
        /// <param name="address">The 32-bit CPU address.</param>
        /// <param name="value">The word to write.</param>
        /// <param name="cycle">The current CPU cycle, which the bus may advance.</param>
        /// <param name="accessKind">The reason for the bus access.</param>
        void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind accessKind);

        /// <summary>
        /// Writes one 32-bit big-endian long word to the emulated bus.
        /// </summary>
        /// <param name="address">The 32-bit CPU address.</param>
        /// <param name="value">The long word to write.</param>
        /// <param name="cycle">The current CPU cycle, which the bus may advance.</param>
        /// <param name="accessKind">The reason for the bus access.</param>
        void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind accessKind);

        /// <summary>
        /// Determines whether an instruction address contains a host gateway.
        /// </summary>
        /// <param name="address">The instruction address to probe.</param>
        /// <returns><see langword="true"/> if the host wants to intercept the instruction.</returns>
        bool HasHostGateway(uint address) => false;

        /// <summary>
        /// Invokes a host gateway previously identified by <see cref="HasHostGateway"/>.
        /// </summary>
        /// <param name="instructionProgramCounter">The address of the host gateway instruction.</param>
        /// <param name="token">The opaque 32-bit token following the gateway opcode.</param>
        /// <param name="state">The mutable CPU state at the trap point.</param>
        /// <returns><see langword="true"/> if the host handled the gateway.</returns>
        bool TryInvokeHostGateway(uint instructionProgramCounter, uint token, M68kCpuState state) => false;

        /// <summary>
        /// Invokes a host gateway and describes how execution continues after the
        /// host routine has completed.  The legacy boolean entry point remains a
        /// completed-gateway compatibility path.
        /// </summary>
        M68kHostGatewayInvocation InvokeHostGateway(uint instructionProgramCounter, uint token, M68kCpuState state)
            => TryInvokeHostGateway(instructionProgramCounter, token, state)
                ? new(true, M68kHostGatewayResult.Completed)
                : default;

        /// <summary>
        /// Notifies external devices that the 68k RESET instruction was executed.
        /// </summary>
        /// <param name="cycle">The CPU cycle at which the reset notification occurs.</param>
        void ResetExternalDevices(long cycle);
    }

    /// <summary>Post-call control flow selected by an atomic host gateway.</summary>
    public enum M68kHostGatewayResult
    {
        /// <summary>Complete the gateway and perform its normal emulated return.</summary>
        Completed,
        /// <summary>Leave the call frame intact and yield at the next outer instruction boundary.</summary>
        BlockCurrentTask,
        /// <summary>Complete normally and request a task selection at the next outer boundary.</summary>
        Reschedule
    }

    /// <summary>Result of looking up and invoking a host gateway.</summary>
    public readonly record struct M68kHostGatewayInvocation(bool Handled, M68kHostGatewayResult Result);

    internal interface IM68kPhysicalAddressMap
    {
        bool IsCpuPhysicalAddressMapped(uint address, int byteCount, M68kBusAccessKind accessKind);
    }

    internal interface IM68kStablePhysicalAddressMap : IM68kPhysicalAddressMap
    {
        uint CpuPhysicalAddressMapGeneration { get; }
    }

    internal interface IM68kFixedPhysicalAddressMap : IM68kPhysicalAddressMap
    {
        bool TryGetCpuPhysicalAddressMappedRange(
            M68kBusAccessKind accessKind,
            out uint startAddress,
            out uint endAddress);
    }

    internal interface IM68kFastMemoryBus
    {
        bool TryReadFastByte(uint address, M68kBusAccessKind accessKind, out byte value);

        bool TryReadFastWord(uint address, M68kBusAccessKind accessKind, out ushort value);

        bool TryReadFastLong(uint address, M68kBusAccessKind accessKind, out uint value);

        bool TryWriteFastByte(uint address, byte value, M68kBusAccessKind accessKind);

        bool TryWriteFastWord(uint address, ushort value, M68kBusAccessKind accessKind);

        bool TryWriteFastLong(uint address, uint value, M68kBusAccessKind accessKind);
    }

    internal readonly record struct M68kDeferredCpuBusCheckpointRequest(
        ulong ConsumedThroughToken,
        long ConsumedVirtualReadyCycle,
        ulong QueueRetirementThroughToken,
        ulong CancellableTrimThroughToken,
        ulong QueueToken0,
        ulong QueueToken1,
        bool HasPendingSuccessor = false,
        long PendingSuccessorVirtualCycle = 0,
        ulong PendingSuccessorPredecessorToken = 0,
        bool PendingSuccessorRequiresIrcGap = false)
    {
        public ulong LastInterruptSampleToken { get; init; }
        public ulong InstructionInterruptSampleToken { get; init; }
    }

    internal readonly record struct M68kDeferredCpuFetchResolution(
        ulong Token,
        long ReadyCycle);

    internal readonly record struct M68kDeferredCpuBusCheckpoint(
        long ArchitecturalRetireCycle,
        long PhysicalNextTransferCycle,
        long LastReadyCycle,
        long QueueReadyCycle0,
        long QueueReadyCycle1,
        byte ResolvedQueueMask,
        bool HasTrimmedPendingTransition = false,
        long TrimmedPendingOriginalCycle = 0,
        long ResolvedPendingRequestCycle = 0,
        ulong TrimmedPendingPredecessorToken = 0,
        bool TrimmedPendingRequiresIrcGap = false,
        bool PendingSuccessorBlocksInstructionEntry = false,
        bool RebaseCpuTimeline = false)
    {
        // A bus replay cursor is not necessarily the CPU's next transfer
        // phase. Null means that this checkpoint committed no known transfer;
        // cycle zero is a valid resolved CPU phase.
        public long? ResolvedCpuNextBusCycle { get; init; }

        // Echo the resolved identity as well as its phase: an empty-journal
        // checkpoint can reuse an earlier result after the queue has changed.
        public M68kDeferredCpuFetchResolution LastInterruptSampleResolution { get; init; }
        public M68kDeferredCpuFetchResolution InstructionInterruptSampleResolution { get; init; }
    }

    internal readonly record struct M68000InterruptSample(
        long Cycle,
        ulong DeferredFetchToken = 0,
        bool Immediate = false,
        bool IncludeSetupBoundary = false)
    {
        // Zero denotes an already-physical sample. Equal cycle numbers do not
        // associate that sample with an unrelated deferred transfer.
        public M68000InterruptSample ResolveDeferredFetch(
            M68kDeferredCpuFetchResolution resolution)
        {
            if (DeferredFetchToken == 0 || DeferredFetchToken != resolution.Token)
            {
                return this;
            }

            return resolution.ReadyCycle == long.MinValue
                ? this
                : this with { Cycle = resolution.ReadyCycle, DeferredFetchToken = 0 };
        }

        public M68000InterruptSample ResolveDeferredFetch(ulong token, long readyCycle)
            => ResolveDeferredFetch(new M68kDeferredCpuFetchResolution(token, readyCycle));
    }

    internal readonly record struct M68kDeferredCpuTrimmedInstructionFetch(
        ulong FirstToken,
        M68kInstructionFetchPublicationPhase PublicationPhase,
        long RetirementFloor,
        M68kInstructionFetchPublicationContext PublicationContext,
        long VirtualRequestedCycle);

    internal interface IM68kDeferredCpuInstructionTiming
    {
        void BeginDeferredCpuInstructionTiming(long cycle);

        void FlushDeferredCpuInstructionTiming(ref long cycle);

        bool IsDeferredCpuBusBatchActive { get; }

        bool IsInternalNoBusWindowEnabled { get; }

        bool HasPhysicalCpuBusCursor => true;

        bool RequiresControlFlowBatchBoundary { get; }

        bool UsesExtendedChipVisibleAdmissionRetry => false;

        bool IsDeferredCpuBusBatchEligibleInstructionFetchWindow(in M68kInstructionFetchWindow window);

        ulong CaptureDeferredCpuInstructionFetchTimingToken();

        void RegisterDeferredCpuInterruptSamples(ulong lastSampleToken, ulong instructionSampleToken)
        {
        }

        M68kDeferredCpuFetchResolution GetDeferredCpuInterruptSampleResolution(ulong token)
            => default;

        bool TryBeginDeferredCpuBusBatch(
            M68kCpuState state,
            long currentCycle,
            long? targetCycle,
            bool allowChipInstructionFetchEpoch,
            uint chipInstructionFetchPreflightAddress,
            long chipInstructionFetchPreflightCycle,
            out long batchTargetCycle,
            out M68kTraceBatchWakeSource wakeSource);

        void BeginDeferredCpuBusBatchExecution();

        void CompleteDeferredCpuBusBatchExecution(
            int instructionCount,
            int skippedInstructionFlushCount);

        bool CanContinueDeferredCpuBusBatch(
            long virtualRetireCycle,
            long batchTargetCycle,
            ulong timingDependencyToken,
            out long projectedRetireCycle);

        bool TryTrimDeferredCpuInstructionFetchSuffix(
            ulong requiredThroughToken,
            out M68kDeferredCpuTrimmedInstructionFetch trimmedFetch);

        M68kDeferredCpuBusCheckpoint SynchronizeDeferredCpuBusBatchTiming(
            ref long cycle,
            in M68kDeferredCpuBusCheckpointRequest request);

        void EndDeferredCpuBusBatch(ref long cycle, M68kDeferredCpuBusBatchExitReason reason);

        bool TryAdvanceInternalNoBusWindow(
            M68kCpuState state,
            long currentCycle,
            int cycles,
            M68kInternalNoBusWindowKind kind);
    }

    internal enum M68kInternalNoBusWindowKind
    {
        Unknown = 0,
        Multiply = 1,
        Divide = 2
    }

    internal enum M68kDeferredCpuBusBatchExitReason
    {
        None = 0,
        Completed = 1,
        TargetCycle = 2,
        MaxInstructions = 3,
        PcLeftFastWindow = 4,
        ChipVisibleAccess = 5,
        Exception = 6,
        HaltedOrStopped = 7,
        Unsupported = 8
    }

    internal interface IM68kCpuDataAccess<TBus, TSelf>
        where TBus : IM68kBus
        where TSelf : struct, IM68kCpuDataAccess<TBus, TSelf>
    {
        static abstract byte ReadByte(TBus bus, uint address, ref long cycle);

        static abstract ushort ReadWord(TBus bus, uint address, ref long cycle);

        static abstract uint ReadLong(TBus bus, uint address, ref long cycle);

        static abstract void WriteByte(TBus bus, uint address, byte value, ref long cycle);

        static abstract void WriteTasByte(TBus bus, uint address, byte value, ref long cycle);

        static abstract void WriteWord(TBus bus, uint address, ushort value, ref long cycle);

        static abstract void WriteLong(TBus bus, uint address, uint value, ref long cycle);
    }

    internal readonly struct M68kNoExactCpuDataAccess<TBus> : IM68kCpuDataAccess<TBus, M68kNoExactCpuDataAccess<TBus>>
        where TBus : IM68kBus
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte ReadByte(TBus bus, uint address, ref long cycle)
            => bus.ReadByte(address, ref cycle, M68kBusAccessKind.CpuDataRead);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ushort ReadWord(TBus bus, uint address, ref long cycle)
            => bus.ReadWord(address, ref cycle, M68kBusAccessKind.CpuDataRead);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint ReadLong(TBus bus, uint address, ref long cycle)
            => bus.ReadLong(address, ref cycle, M68kBusAccessKind.CpuDataRead);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteByte(TBus bus, uint address, byte value, ref long cycle)
            => bus.WriteByte(address, value, ref cycle, M68kBusAccessKind.CpuDataWrite);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteTasByte(TBus bus, uint address, byte value, ref long cycle)
            => WriteByte(bus, address, value, ref cycle);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteWord(TBus bus, uint address, ushort value, ref long cycle)
            => bus.WriteWord(address, value, ref cycle, M68kBusAccessKind.CpuDataWrite);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void WriteLong(TBus bus, uint address, uint value, ref long cycle)
            => bus.WriteLong(address, value, ref cycle, M68kBusAccessKind.CpuDataWrite);
    }

    internal readonly struct M68kCpuBusPhase
    {
        public M68kCpuBusPhase(
            uint instructionProgramCounter,
            long instructionStartCycle,
            long instructionEntryBusCycle,
            int instructionEntryPrefetchCount,
            long instructionEntryReadyCycle0,
            long instructionEntryReadyCycle1,
            uint address,
            M68kOperandSize size,
            long requestedCycle,
            long completedCycle,
            M68kBusAccessKind accessKind,
            bool isWrite,
            ushort statusRegister)
        {
            InstructionProgramCounter = instructionProgramCounter;
            InstructionStartCycle = instructionStartCycle;
            InstructionEntryBusCycle = instructionEntryBusCycle;
            InstructionEntryPrefetchCount = instructionEntryPrefetchCount;
            InstructionEntryReadyCycle0 = instructionEntryReadyCycle0;
            InstructionEntryReadyCycle1 = instructionEntryReadyCycle1;
            Address = address;
            Size = size;
            RequestedCycle = requestedCycle;
            CompletedCycle = completedCycle;
            AccessKind = accessKind;
            IsWrite = isWrite;
            StatusRegister = statusRegister;
        }

        public uint InstructionProgramCounter { get; }

        public long InstructionStartCycle { get; }

        public long InstructionEntryBusCycle { get; }

        public int InstructionEntryPrefetchCount { get; }

        public long InstructionEntryReadyCycle0 { get; }

        public long InstructionEntryReadyCycle1 { get; }

        public uint Address { get; }

        public M68kOperandSize Size { get; }

        public long RequestedCycle { get; }

        public long CompletedCycle { get; }

        public M68kBusAccessKind AccessKind { get; }

        public bool IsWrite { get; }

        public ushort StatusRegister { get; }
    }

    internal interface IM68kCpuBusPhaseTrace
    {
        bool CpuBusPhaseTracingEnabled { get; }

        void RecordCpuBusPhase(in M68kCpuBusPhase phase);
    }

    internal readonly record struct M68kInstructionRetirementTrace(
        uint ProgramCounter,
        ushort Opcode,
        long StartCycle,
        long RetireCycle);

    internal interface IM68kInstructionRetirementTrace
    {
        bool InstructionRetirementTracingEnabled { get; }

        void RecordInstructionRetirement(in M68kInstructionRetirementTrace trace);
    }

    internal readonly record struct M68000BusAccessTiming(
        long ReadyCycle,
        long NextBusCycle);

    internal interface IM68000BusCycleTiming
    {
        int M68000BusCycleStartDelay { get; }

        bool RequiresExactM68000PipelineFallback { get; }

        M68000BusAccessTiming GetM68000BusAccessTiming(
            uint address,
            M68kOperandSize size,
            M68kBusAccessKind accessKind,
            bool isWrite,
            long requestedCycle,
            long completedCycle);
    }

    internal readonly struct M68kInstructionFetchWindow
    {
        public static M68kInstructionFetchWindow Empty { get; } = new(
            [],
            0,
            0,
            0,
            0,
            0,
            [],
            0);

        public M68kInstructionFetchWindow(
            byte[] memory,
            int memoryOffset,
            uint startAddress,
            uint endAddressExclusive,
            uint addressMask,
            int busTag,
            uint[] generationSource,
            uint generation)
        {
            Memory = memory ?? throw new ArgumentNullException(nameof(memory));
            MemoryOffset = memoryOffset;
            StartAddress = startAddress;
            EndAddressExclusive = endAddressExclusive;
            AddressMask = addressMask;
            BusTag = busTag;
            GenerationSource = generationSource ?? throw new ArgumentNullException(nameof(generationSource));
            Generation = generation;
        }

        public byte[] Memory { get; }

        public int MemoryOffset { get; }

        public uint StartAddress { get; }

        public uint EndAddressExclusive { get; }

        public uint AddressMask { get; }

        public int BusTag { get; }

        public uint[] GenerationSource { get; }

        public uint Generation { get; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsWord(uint address)
        {
            var generationSource = GenerationSource;
            if (generationSource.Length == 0 ||
                generationSource[0] != Generation)
            {
                return false;
            }

            var normalized = address & AddressMask;
            return normalized >= StartAddress &&
                normalized < EndAddressExclusive &&
                (ulong)normalized + 1u < EndAddressExclusive;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ushort ReadWord(uint address)
        {
            var offset = MemoryOffset + checked((int)((address & AddressMask) - StartAddress));
            return (ushort)((Memory[offset] << 8) | Memory[offset + 1]);
        }
    }

    internal enum M68kInstructionFetchPublicationPhase : byte
    {
        Required = 0,
        RetirementQueue = 1,
        CancellableSuccessor = 2,
        InterruptibleBranchTarget = 3,
        CommittedBranchTargetTail = 4,
        CommittedMemoryWritebackSuccessor = 5,
        CommittedDisplacedDbccTargetHead = 6,
        CommittedDisplacedDbccTargetTail = 7
    }

    internal sealed class M68kInstructionFetchInterruptedException : Exception
    {
        public M68kInstructionFetchInterruptedException(
            long boundaryCycle,
            long requestedCycle,
            in M68kInstructionFetchPublicationContext publicationContext,
            bool retainedCommittedTargetPair = false,
            int pendingBranchControlCycles = 0)
        {
            BoundaryCycle = boundaryCycle;
            RequestedCycle = requestedCycle;
            PublicationContext = publicationContext;
            RetainedCommittedTargetPair = retainedCommittedTargetPair;
            PendingBranchControlCycles = pendingBranchControlCycles;
        }

        public long BoundaryCycle { get; }
        public long RequestedCycle { get; }
        public M68kInstructionFetchPublicationContext PublicationContext { get; }
        public bool RetainedCommittedTargetPair { get; }
        public int PendingBranchControlCycles { get; }
    }

    internal static class M68000BranchInterruptTransition
    {
        private const int RetainedTargetOverlapCycles = 4;
        private const int DrainedEntryQueueCommittedTailThresholdCycles = 5;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool HasRetainedCompletedTargetWord(
            bool hasCancellableSuccessor,
            int prefetchCount,
            long firstWordReadyCycle,
            long currentCycle)
            => hasCancellableSuccessor &&
                prefetchCount == 1 &&
                firstWordReadyCycle <= currentCycle;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int GetExceptionEntryAdjustment(
            int prefetchCount,
            long firstWordReadyCycle,
            long interruptBoundaryCycle,
            int entryPrefetchCount,
            long entryFirstWordReadyCycle)
        {
            if (prefetchCount == 0 &&
                entryPrefetchCount == 2)
            {
                var elapsedEntryCycles =
                    interruptBoundaryCycle - entryFirstWordReadyCycle;
                // A fully drained entry queue has already paid its complete
                // physical tail and overlaps exception entry.
                if (elapsedEntryCycles >=
                    DrainedEntryQueueCommittedTailThresholdCycles)
                {
                    var boundedElapsedCycles = Math.Min(
                        elapsedEntryCycles,
                        (int.MaxValue + 1L) / 2);
                    return (int)((boundedElapsedCycles * 2) - 1);
                }
            }

            return prefetchCount == 1 && firstWordReadyCycle <= interruptBoundaryCycle
                ? -RetainedTargetOverlapCycles
                : 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int GetCommittedTargetPairExceptionEntryAdjustment()
            => -8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static M68000InterruptedBranchRetirement GetInterruptedRetirement(
            long committedRetireCycle,
            long interruptBoundaryCycle)
            => new(
                interruptBoundaryCycle,
                Math.Max(committedRetireCycle, interruptBoundaryCycle));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long GetExceptionEntryFence(
            bool hasRetainedCompletedTargetWord,
            long exceptionEntryNotBeforeCycle,
            long firstWordReadyCycle)
            => hasRetainedCompletedTargetWord
                ? Math.Max(exceptionEntryNotBeforeCycle, firstWordReadyCycle)
                : exceptionEntryNotBeforeCycle;

    }

    internal readonly record struct M68000InterruptedBranchRetirement(
        long InternalRetireCycle,
        long PhysicalTailCycle);

    internal enum M68kBranchInterruptTransitionKind : byte
    {
        None,
        Conditional,
        Unconditional,
        Dbcc
    }

    internal readonly record struct M68kInstructionFetchPublicationContext(
        long Group,
        long EntryBusCycle,
        int EntryPrefetchCount,
        long EntryReadyCycle0,
        long EntryReadyCycle1,
        ulong EntryTimingToken0,
        ulong EntryTimingToken1,
        long InstructionEntryCycle = 0,
        ulong PredecessorToken = 0,
        bool RequiresIrcGap = false,
        bool CapturedDuringDeferredBatch = false,
        ushort StatusRegister = 0,
        M68000IplPipelineState IplPipelineState = default,
        long LastInterruptSampleCycle = long.MinValue,
        int PendingInternalCycles = 0,
        M68kBranchInterruptTransitionKind BranchTransitionKind = M68kBranchInterruptTransitionKind.None);

    internal interface IM68kInstructionFetchWindowBus
    {
        bool TryGetInstructionFetchWindow(uint address, out M68kInstructionFetchWindow window);

        void CommitInstructionFetchWindowWord(
            in M68kInstructionFetchWindow window,
            uint address,
            ref long cycle,
            M68kInstructionFetchPublicationPhase publicationPhase = M68kInstructionFetchPublicationPhase.Required,
            long retirementFloor = long.MinValue,
            in M68kInstructionFetchPublicationContext publicationContext = default);

        ushort ReadInstructionFetchWindowWord(
            in M68kInstructionFetchWindow window,
            uint address,
            ref long cycle,
            M68kInstructionFetchPublicationPhase publicationPhase = M68kInstructionFetchPublicationPhase.Required,
            long retirementFloor = long.MinValue,
            in M68kInstructionFetchPublicationContext publicationContext = default)
        {
            CommitInstructionFetchWindowWord(
                in window,
                address,
                ref cycle,
                publicationPhase,
                retirementFloor,
                in publicationContext);
            return window.ReadWord(address);
        }
    }

    internal readonly struct M68kFixedPlanRunWindow
    {
        public M68kFixedPlanRunWindow(
            in M68kInstructionFetchWindow fetchWindow,
            int readyCycleOffset,
            int nextBusCycleOffset,
            bool deferredBatchEligible)
        {
            FetchWindow = fetchWindow;
            ReadyCycleOffset = readyCycleOffset;
            NextBusCycleOffset = nextBusCycleOffset;
            DeferredBatchEligible = deferredBatchEligible;
        }

        public M68kInstructionFetchWindow FetchWindow { get; }

        public int ReadyCycleOffset { get; }

        public int NextBusCycleOffset { get; }

        public bool DeferredBatchEligible { get; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool ContainsWord(uint address)
            => FetchWindow.ContainsWord(address);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ushort ReadWord(uint address)
            => FetchWindow.ReadWord(address);
    }

    internal interface IM68kFixedPlanRunBus
    {
        bool TryGetFixedPlanRunWindow(uint address, out M68kFixedPlanRunWindow window);
    }

    internal enum M68kTraceBatchWakeSource
    {
        Unknown = 0,
        TargetCycle,
        PendingInterrupt,
        VerticalBlank,
        HorizontalSyncTod,
        CiaTimer,
        Disk,
        Paula,
        Copper,
        Blitter
    }

    /// <summary>
    /// Common interface for Copper68k CPU cores.
    /// </summary>
    public interface IM68kCore : IDisposable
    {
        /// <summary>
        /// Gets the mutable CPU register and execution state.
        /// </summary>
        M68kCpuState State { get; }

        /// <summary>
        /// Executes one logical CPU instruction or one idle cycle while halted or stopped.
        /// </summary>
        /// <returns>The number of machine cycles advanced by the instruction.</returns>
        int ExecuteInstruction();

        /// <summary>
        /// Resets the CPU core to a supplied entry point and supervisor stack pointer.
        /// </summary>
        /// <param name="programCounter">The reset program counter.</param>
        /// <param name="stackPointer">The reset supervisor stack pointer.</param>
        void Reset(uint programCounter, uint stackPointer);

        /// <summary>
        /// Starts executing a host-provided subroutine and pushes a return address on the active stack.
        /// </summary>
        /// <param name="address">The subroutine entry address.</param>
        /// <param name="stackPointer">The stack pointer to use before pushing the return address.</param>
        /// <param name="returnAddress">The return address to push.</param>
        void BeginSubroutine(uint address, uint stackPointer, uint returnAddress);

        /// <summary>
        /// Replaces task-local architectural state while retaining global machine
        /// time and clearing backend execution state owned by the previous task.
        /// </summary>
        void SwitchTaskContext(M68kCpuState next) => State.CopyTaskContextFrom(next);

        /// <summary>
        /// Requests an interrupt at the specified level.
        /// </summary>
        /// <param name="level">The interrupt priority level, from 1 through 7.</param>
        /// <param name="vectorAddress">The byte offset of the vector entry in the active vector table.</param>
        void RequestInterrupt(int level, uint vectorAddress);
    }

    internal interface IM68kInstructionBoundary
    {
        bool BeforeInstruction();

        void AfterInstruction(long previousCycle, long currentCycle);
    }

    internal interface IM68kTraceBatchDiagnosticsBoundary
    {
        M68kTraceBatchWakeSource LastTraceBatchWakeSource { get; }
    }

    internal interface IM68kStoppedCpuFastForwardBoundary : IM68kInstructionBoundary
    {
        bool TryFastForwardStoppedInstruction(M68kCpuState state, long targetCycle, out long advancedCycles);
    }

    internal interface IM68kPureCpuTraceBatchBoundary : IM68kInstructionBoundary
    {
        bool TryBeginPureCpuTraceBatch(M68kCpuState state, long targetCycle, out long batchTargetCycle);

        void AfterPureCpuTraceBatch(long previousCycle, long currentCycle, int instructionCount);
    }

    internal interface IM68kBusAccessTraceBatchBoundary : IM68kInstructionBoundary
    {
        // The current CPU-visible edge stays fixed when a batch returns before
        // it. A host that grants a new relative quantum leaves this disabled.
        bool PreservesBusDeadlineOnEarlyReturn => false;

        bool TryBeginBusAccessTraceBatch(M68kCpuState state, long targetCycle, out long batchTargetCycle);

        void AfterBusAccessTraceBatch(long previousCycle, long currentCycle, int instructionCount);
    }

    /// <summary>
    /// Opts a simple hardware boundary into the conservative visible-bus
    /// NOP/short-branch loop batch. Every instruction fetch still enters the
    /// normal bus; other planned instruction kinds remain scalar.
    /// </summary>
    internal interface IM68kConservativeBusAccessBatchBoundary :
        IM68kBusAccessTraceBatchBoundary
    {
    }

    internal interface IM68kDeferredCpuBusBatchBoundary
    {
        bool TryPrepareDeferredCpuBusBatch(M68kCpuState state);

        long ClampDeferredCpuBusBatchTarget(M68kCpuState state, long targetCycle);

        void AfterDeferredCpuBusBatch(long previousCycle, long currentCycle, int instructionCount);
    }

    internal interface IM68000PrefetchDiagnostics
    {
        M68000PrefetchDiagnosticState CapturePrefetchDiagnosticState();
    }

    internal interface IM68000InterruptRecognition
    {
        long LastInterruptSampleCycle { get; }

        bool HasRecognizedInterrupt(
            int pinLevel,
            long pinChangeCycle,
            int interruptMask);
    }

    internal readonly record struct M68000IplPipelineState(
        int PinLevel,
        long PinChangeCycle,
        int PreviousPinLevel,
        long PreviousPinChangeCycle,
        int LatchedLevel,
        int SecondaryLevel,
        long EvaluatedSampleCycle,
        int EvaluatedSampleLevel)
    {
        private const int CurrentPinSetupCycles = 4;
        private const int PreviousPinSetupCycles = 2;

        public static M68000IplPipelineState Reset => new(
            PinLevel: 0,
            PinChangeCycle: long.MinValue,
            PreviousPinLevel: 0,
            PreviousPinChangeCycle: long.MinValue,
            LatchedLevel: 0,
            SecondaryLevel: 0,
            EvaluatedSampleCycle: long.MinValue,
            EvaluatedSampleLevel: 0);

        public M68000IplPipelineState SampleNext(
            int pinLevel,
            long pinChangeCycle,
            long sampleCycle,
            bool immediate,
            bool includeSetupBoundary,
            out int sampledLevel)
        {
            pinLevel &= 7;
            var state = this;
            if (pinLevel != state.PinLevel)
            {
                state = state with
                {
                    PreviousPinLevel = state.PinLevel,
                    PreviousPinChangeCycle = state.PinChangeCycle,
                    PinLevel = pinLevel,
                    PinChangeCycle = pinChangeCycle
                };
            }
            else if (state.PinChangeCycle == long.MinValue && pinChangeCycle != long.MinValue)
            {
                state = state with { PinChangeCycle = pinChangeCycle };
            }

            if (sampleCycle == state.EvaluatedSampleCycle)
            {
                sampledLevel = state.EvaluatedSampleLevel;
                return state;
            }

            var latchedLevel = state.LatchedLevel;
            var secondaryLevel = 0;
            if (immediate)
            {
                // An operand-phase poll has time before retirement to use the
                // pin visible at the sample. The later poll needs setup time.
                latchedLevel = state.PinChangeCycle <= sampleCycle
                    ? state.PinLevel
                    : state.PreviousPinLevel;
            }
            else if (IsStableBefore(
                state.PinChangeCycle,
                sampleCycle,
                CurrentPinSetupCycles,
                strictBoundary: !includeSetupBoundary))
            {
                latchedLevel = state.PinLevel;
            }
            else if (IsStableBefore(
                state.PreviousPinChangeCycle,
                sampleCycle,
                PreviousPinSetupCycles,
                strictBoundary: false))
            {
                latchedLevel = state.PreviousPinLevel;
            }
            else
            {
                secondaryLevel = state.PinLevel;
            }

            sampledLevel = latchedLevel;
            return state with
            {
                // The secondary latch is promoted after the instruction-boundary
                // interrupt decision and becomes the primary input to the next
                // boundary. Zero is the inactive IPL value and needs no promotion.
                LatchedLevel = secondaryLevel != 0 ? secondaryLevel : latchedLevel,
                SecondaryLevel = 0,
                EvaluatedSampleCycle = sampleCycle,
                EvaluatedSampleLevel = sampledLevel
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsStableBefore(
            long changeCycle,
            long sampleCycle,
            int setupCycles,
            bool strictBoundary)
        {
            if (changeCycle == long.MinValue)
            {
                return true;
            }

            var elapsed = sampleCycle - changeCycle;
            return strictBoundary ? elapsed > setupCycles : elapsed >= setupCycles;
        }
    }

    internal readonly record struct M68000PrefetchDiagnosticState(
        uint ProgramCounter,
        long Cycles,
        uint PrefetchAddress,
        int PrefetchCount,
        ushort Word0,
        ushort Word1,
        long ReadyCycle0,
        long ReadyCycle1,
        long BusCycle,
        long RetireBusCycle,
        long InstructionStartCycle,
        long InstructionCycleFloor,
        int PendingInternalCycles,
        bool SkipRetirePrefetchTopUp,
        bool HasPendingPrefetch = false,
        uint PendingPrefetchAddress = 0,
        long PendingPrefetchEarliestCycle = 0,
        M68kInstructionFetchPublicationPhase PendingPublicationPhase =
            M68kInstructionFetchPublicationPhase.Required,
        long PendingVirtualRequestedCycle = 0,
        long PendingPublicationGroup = 0,
        long PendingPublicationEntryBusCycle = 0,
        bool PendingBlocksInstructionEntry = false,
        long ExceptionEntryNotBeforeCycle = 0,
        int InterruptEntryBranchTailAdjustmentCycles = 0,
        long BranchInterruptBoundaryCycle = long.MinValue,
        long BranchInterruptRequestedCycle = long.MinValue,
        long BranchInterruptRetireCycle = long.MinValue,
        int BranchInterruptEntryPrefetchCount = 0,
        long BranchInterruptEntryBusCycle = 0,
        long BranchInterruptEntryReadyCycle0 = 0,
        long BranchInterruptInstructionEntryCycle = 0,
        M68000IplPipelineState IplPipelineState = default,
        long LastInterruptSampleCycle = long.MinValue,
        ulong BranchInterruptEntryTimingToken0 = 0,
        ulong BranchInterruptEntryTimingToken1 = 0,
        ulong BranchInterruptPredecessorToken = 0,
        bool BranchInterruptRequiresIrcGap = false,
        bool BranchInterruptCapturedDuringDeferredBatch = false,
        int BranchInterruptPendingInternalCycles = 0)
    {
        public bool PendingPrefetchAddressPhaseIssued { get; init; }
    }

    internal interface IM68kBatchCore : IM68kCore
    {
        int ExecuteInstructions(int maxInstructions, long? targetCycle, IM68kInstructionBoundary boundary);
    }

    internal interface IM68kJitFallbackFetchSynchronization
    {
        void SynchronizeInstructionFetch();
    }

    internal readonly record struct M68000PipelineState(
        uint PrefetchAddress,
        ushort Word0,
        ushort Word1,
        long ReadyCycle0,
        long ReadyCycle1,
        bool DeferredBatchEligible0,
        bool DeferredBatchEligible1,
        int PrefetchCount,
        bool ConsumeWithoutPrefetch,
        bool SkipRetirePrefetchTopUp,
        long NextBusTransferCycle,
        long LastBusReadyCycle,
        long RetireBusCycle,
        int PendingInternalCycles,
        bool HasPendingPrefetch = false,
        uint PendingPrefetchAddress = 0,
        long PendingPrefetchEarliestCycle = 0,
        long ExceptionEntryNotBeforeCycle = 0,
        bool PendingBlocksInstructionEntry = false,
        ulong TimingToken0 = 0,
        ulong TimingToken1 = 0,
        M68kInstructionFetchPublicationPhase PendingPublicationPhase =
            M68kInstructionFetchPublicationPhase.Required,
        long PendingRetirementFloor = long.MinValue,
        M68kInstructionFetchPublicationContext PendingPublicationContext = default,
        long PendingVirtualRequestedCycle = 0,
        long PublicationGroup = 0,
        bool NextInstructionFollowsExpiredDbcc = false,
        int InterruptEntryBranchTailAdjustmentCycles = 0,
        M68000IplPipelineState IplPipelineState = default,
        long LastInterruptSampleCycle = long.MinValue)
    {
        public ulong LastBusReadyTimingToken { get; init; }
        public ulong LastInterruptSampleTimingToken { get; init; }
        public bool LastInterruptSampleImmediate { get; init; }
        public bool LastInterruptSampleIncludesSetupBoundary { get; init; }
        public bool PendingPrefetchAddressPhaseIssued { get; init; }
    }

    internal interface IM68000PipelineStateTransfer
    {
        bool IsNextBusTransferAt(long cycle, int clocksAfterReady);

        M68000PipelineState ExportM68000PipelineState();

        void ImportM68000PipelineState(in M68000PipelineState state);
    }

    internal enum M68kBackendKind
    {
        AccurateM68000 = 0,
        AccurateM68020 = 1,
        FastM68000 = 2,
        JitM68000 = 3,
        Cpu32 = 4,
        AccurateM68030 = 5,
        AccurateM68040 = 6,
        JitM68040 = 7,
        AccurateM68EC020 = 8
    }

    /// <summary>
    /// Creates Copper68k CPU cores for public CPU models.
    /// </summary>
    public interface IM68kCoreFactory
    {
        /// <summary>
        /// Creates a CPU core for the requested model.
        /// </summary>
        /// <param name="model">The CPU model to emulate.</param>
        /// <param name="bus">The bus implementation used by the CPU core.</param>
        /// <returns>A new CPU core instance.</returns>
        IM68kCore Create(M68kCpuModel model, IM68kBus bus);
    }

    internal interface IM68kBackendCoreFactory : IM68kCoreFactory
    {
        IM68kCore Create(M68kBackendKind backend, IM68kBus bus);
    }

    /// <summary>
    /// Default factory for Copper68k CPU cores.
    /// </summary>
    public sealed class M68kCoreFactory : IM68kBackendCoreFactory
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="M68kCoreFactory"/> class.
        /// </summary>
        public M68kCoreFactory()
        {
        }

        /// <summary>
        /// Gets the shared default factory instance.
        /// </summary>
        public static M68kCoreFactory Default { get; } = new M68kCoreFactory();

        internal static M68kOpcodePlanDispatch M68000OpcodePlanDispatch { get; set; } = M68kOpcodePlanDispatch.KindTable;

        internal static M68kInterpreterCore<TBus, TCpuDataAccess> CreateM68000Core<TBus, TCpuDataAccess>(
            TBus bus,
            TCpuDataAccess cpuDataAccess,
            M68kCpuState? state = null,
            M68kInstructionFrequencyMatrix? instructionFrequency = null,
            bool enableInstructionFetchWindow = true,
            bool enableCpuBusPhaseTrace = true,
            bool enableOpcodePlan = true,
            M68kOpcodePlanDispatch? opcodePlanDispatch = null)
            where TBus : IM68kBus
            where TCpuDataAccess : struct, IM68kCpuDataAccess<TBus, TCpuDataAccess>
            => new M68kInterpreterCore<TBus, TCpuDataAccess>(
                bus,
                cpuDataAccess,
                state ?? new M68kCpuState(),
                instructionFrequency,
                enableInstructionFetchWindow,
                enableCpuBusPhaseTrace,
                enableOpcodePlan,
                opcodePlanDispatch ?? M68000OpcodePlanDispatch);

        /// <summary>
        /// Creates an experimental PAL A1200 68EC020 core at two native clocks per
        /// motherboard clock, with long Chip/ROM and byte CIA/Gayle timing rules.
        /// The host owns physical bus arbitration; this profile does not certify
        /// cache, pipeline or complete motherboard timing against real hardware.
        /// </summary>
        /// <param name="bus">The host A1200 bus and canonical motherboard clock.</param>
        /// <returns>A new 24-bit 68EC020 interpreter.</returns>
        public IM68kCore CreateA1200Ec020(IM68kBus bus)
            => new M68EC020Interpreter(bus, M68020CpuProfile.A1200Ec02014Mhz);

        /// <inheritdoc />
        public IM68kCore Create(M68kCpuModel model, IM68kBus bus)
        {
            return model switch
            {
                M68kCpuModel.M68000 => new M68kInterpreter(bus, opcodePlanDispatch: M68000OpcodePlanDispatch),
                M68kCpuModel.M68010 => new M68010Interpreter(bus),
                M68kCpuModel.M68020 => new M68020Interpreter(bus),
                M68kCpuModel.M68EC020 => new M68EC020Interpreter(bus),
                M68kCpuModel.M68030 => new M68030Interpreter(bus),
                M68kCpuModel.M68040 => new M68040Interpreter(bus),
                M68kCpuModel.M68060 => new M68060Interpreter(bus),
                _ => throw new M68kEmulationException($"The requested M68k CPU model is not implemented: {model}.")
            };
        }

        /// <summary>
        /// Creates a CPU core for the requested model and execution options.
        /// </summary>
        /// <param name="model">The CPU model to emulate.</param>
        /// <param name="bus">The bus implementation used by the CPU core.</param>
        /// <param name="options">The core creation options.</param>
        /// <returns>A new CPU core instance.</returns>
        public IM68kCore Create(M68kCpuModel model, IM68kBus bus, M68kCoreOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.ExecutionMode == M68kExecutionMode.Interpreter)
            {
                return model == M68kCpuModel.M68060 && options.DisableM68060FpuOnReset
                    ? new M68060Interpreter(bus, disableFpuOnReset: true)
                    : Create(model, bus);
            }

            if (options.ExecutionMode != M68kExecutionMode.Jit)
            {
                throw new M68kEmulationException($"The requested M68k execution mode is not implemented: {options.ExecutionMode}.");
            }

            if (model != M68kCpuModel.M68040)
            {
                throw new M68kEmulationException("Copper68k JIT execution is supported only for MC68040 cores.");
            }

            if (bus is not IM68kJitBus)
            {
                throw new M68kEmulationException("Copper68k MC68040 JIT execution requires a bus that implements IM68kJitBus.");
            }

            return M68kJitCore.CreateM68040(bus, options.EnableUncachedFastRamTraces);
        }

        internal IM68kCore Create(M68kBackendKind backend, IM68kBus bus)
        {
            if (backend == M68kBackendKind.AccurateM68000)
            {
                return new M68kInterpreter(bus, opcodePlanDispatch: M68000OpcodePlanDispatch);
            }

            if (backend == M68kBackendKind.AccurateM68020)
            {
                return new M68020Interpreter(bus, M68020CpuProfile.OcsAccelerator14Mhz);
            }

            if (backend == M68kBackendKind.AccurateM68EC020)
            {
                return new M68EC020Interpreter(bus, M68020CpuProfile.OcsAccelerator14Mhz);
            }

            if (backend == M68kBackendKind.AccurateM68030)
            {
                return new M68030Interpreter(bus, M68020CpuProfile.Ocs68030Accelerator14Mhz);
            }

            if (backend == M68kBackendKind.AccurateM68040)
            {
                return new M68040Interpreter(bus, M68020CpuProfile.Ocs68040Accelerator25Mhz);
            }

            if (backend == M68kBackendKind.JitM68000)
            {
                return new M68kJitCore(bus);
            }

            if (backend == M68kBackendKind.JitM68040)
            {
                return M68kJitCore.CreateM68040(bus);
            }

            throw new M68kEmulationException($"The requested M68k backend is not implemented: {backend}.");
        }

        IM68kCore IM68kBackendCoreFactory.Create(M68kBackendKind backend, IM68kBus bus)
            => Create(backend, bus);
    }

    /// <summary>
    /// Mutable 68k register, control, and timing state shared by Copper68k cores.
    /// </summary>
    public sealed class M68kCpuState
    {
        /// <summary>
        /// Condition-code bit for carry.
        /// </summary>
        public const ushort Carry = 0x0001;

        /// <summary>
        /// Condition-code bit for overflow.
        /// </summary>
        public const ushort Overflow = 0x0002;

        /// <summary>
        /// Condition-code bit for zero.
        /// </summary>
        public const ushort Zero = 0x0004;

        /// <summary>
        /// Condition-code bit for negative.
        /// </summary>
        public const ushort Negative = 0x0008;

        /// <summary>
        /// Condition-code bit for extend.
        /// </summary>
        public const ushort Extend = 0x0010;

        /// <summary>
        /// Status-register bit for 68020+ master stack mode.
        /// </summary>
        public const ushort Master = 0x1000;

        /// <summary>
        /// Status-register bit for supervisor mode.
        /// </summary>
        public const ushort Supervisor = 0x2000;

        /// <summary>
        /// Status-register bit for 68000 trace mode.
        /// </summary>
        public const ushort Trace = 0x8000;

        /// <summary>
        /// Hardware reset status register value: supervisor mode with interrupt mask 7.
        /// </summary>
        public const ushort ResetStatusRegister = 0x2700;
        private const ushort M68000StatusRegisterMask = Trace | Supervisor | 0x0700 | ConditionCodeMask;
        private const ushort M68020StatusRegisterMask = Trace | 0x4000 | Master | Supervisor | 0x0700 | ConditionCodeMask;
        private const ushort ConditionCodeMask = Carry | Overflow | Zero | Negative | Extend;

        /// <summary>
        /// Gets the eight data registers D0 through D7.
        /// </summary>
        public uint[] D { get; } = new uint[8];

        /// <summary>
        /// Gets the eight address registers A0 through A7. A7 is the currently active stack pointer.
        /// </summary>
        public uint[] A { get; } = new uint[8];

        private ushort _statusRegister = Supervisor;

        /// <summary>
        /// Initializes a new instance of the <see cref="M68kCpuState"/> class.
        /// </summary>
        public M68kCpuState()
        {
        }

        /// <summary>
        /// Replaces this architectural CPU state with another task's saved state.
        /// This is deliberately an in-place transfer so CPU cores and JITs retain
        /// their stable State instance while an operating-system scheduler swaps
        /// guest tasks.
        /// </summary>
        public void CopyFrom(M68kCpuState source)
        {
            ArgumentNullException.ThrowIfNull(source);
            Array.Copy(source.D, D, D.Length);
            Array.Copy(source.A, A, A.Length);
            UserStackPointer = source.UserStackPointer;
            SupervisorStackPointer = source.SupervisorStackPointer;
            MasterStackPointer = source.MasterStackPointer;
            M68020StackModeEnabled = source.M68020StackModeEnabled;
            M68060StackModeEnabled = source.M68060StackModeEnabled;
            _statusRegister = source._statusRegister;
            ProgramCounter = source.ProgramCounter;
            VectorBaseRegister = source.VectorBaseRegister;
            SourceFunctionCode = source.SourceFunctionCode;
            DestinationFunctionCode = source.DestinationFunctionCode;
            CacheControlRegister = source.CacheControlRegister;
            CacheAddressRegister = source.CacheAddressRegister;
            M68060ProcessorConfiguration = source.M68060ProcessorConfiguration;
            M68060BusControl = source.M68060BusControl;
            Cycles = source.Cycles;
            NativeCycles = source.NativeCycles;
            Halted = source.Halted;
            Stopped = source.Stopped;
            LastOpcode = source.LastOpcode;
            LastInstructionProgramCounter = source.LastInstructionProgramCounter;
            M68040PendingFpuExceptions.CopyFrom(source.M68040PendingFpuExceptions);
        }

        /// <summary>
        /// Replaces only state which belongs to an emulated task.  Machine time
        /// and CPU run-state are global and must never be restored by Exec task
        /// switching.
        /// </summary>
        public void CopyTaskContextFrom(M68kCpuState source)
        {
            ArgumentNullException.ThrowIfNull(source);
            Array.Copy(source.D, D, D.Length);
            Array.Copy(source.A, A, A.Length);
            UserStackPointer = source.UserStackPointer;
            SupervisorStackPointer = source.SupervisorStackPointer;
            MasterStackPointer = source.MasterStackPointer;
            M68020StackModeEnabled = source.M68020StackModeEnabled;
            M68060StackModeEnabled = source.M68060StackModeEnabled;
            _statusRegister = source._statusRegister;
            ProgramCounter = source.ProgramCounter;
            VectorBaseRegister = source.VectorBaseRegister;
            SourceFunctionCode = source.SourceFunctionCode;
            DestinationFunctionCode = source.DestinationFunctionCode;
            CacheControlRegister = source.CacheControlRegister;
            CacheAddressRegister = source.CacheAddressRegister;
            LastOpcode = source.LastOpcode;
            LastInstructionProgramCounter = source.LastInstructionProgramCounter;
            M68040PendingFpuExceptions.CopyFrom(source.M68040PendingFpuExceptions);
        }

        /// <summary>
        /// Gets or sets the program counter.
        /// </summary>
        public uint ProgramCounter { get; set; }

        /// <summary>
        /// Gets or sets the 16-bit status register.
        /// </summary>
        /// <remarks>
        /// Setting this property updates the active A7 stack pointer when supervisor/user or
        /// 68020+ master/interrupt stack mode changes.
        /// </remarks>
        public ushort StatusRegister
        {
            get => _statusRegister;
            set => SetStatusRegister(value);
        }

        /// <summary>
        /// Gets the saved user stack pointer.
        /// </summary>
        public uint UserStackPointer { get; private set; }

        /// <summary>
        /// Gets the saved supervisor stack pointer.
        /// </summary>
        public uint SupervisorStackPointer { get; private set; }

        /// <summary>
        /// Gets the 68020+ interrupt stack pointer.
        /// </summary>
        public uint InterruptStackPointer => SupervisorStackPointer;

        /// <summary>
        /// Gets the 68020+ master stack pointer.
        /// </summary>
        public uint MasterStackPointer { get; private set; }

        /// <summary>
        /// Gets or sets the 68010+ vector base register.
        /// </summary>
        public uint VectorBaseRegister { get; set; }

        /// <summary>
        /// Gets or sets the 68020+ source function-code register value.
        /// </summary>
        public uint SourceFunctionCode { get; set; }

        /// <summary>
        /// Gets or sets the 68020+ destination function-code register value.
        /// </summary>
        public uint DestinationFunctionCode { get; set; }

        /// <summary>
        /// Gets or sets the 68020+/68040 cache control register value.
        /// </summary>
        public uint CacheControlRegister { get; set; }

        /// <summary>
        /// Gets or sets the 68040 cache address register value.
        /// </summary>
        public uint CacheAddressRegister { get; set; }

        internal M68040FpuState M68040Fpu { get; } = new M68040FpuState();

        internal M68040PendingFpuExceptions M68040PendingFpuExceptions { get; } = new();

        internal M68040MmuState M68040Mmu { get; } = new M68040MmuState();

        internal uint M68060ProcessorConfiguration { get; set; } = 0x0430_0000;
        internal uint M68060BusControl { get; set; }

        /// <summary>
        /// Gets or sets the elapsed 68k machine-cycle count.
        /// </summary>
        public long Cycles { get; set; }

        /// <summary>
        /// Gets or sets the elapsed native-cycle count used by 68020+ timing profiles.
        /// </summary>
        public long NativeCycles { get; set; }

        /// <summary>
        /// Gets or sets whether the core is halted.
        /// </summary>
        public bool Halted { get; set; }

        /// <summary>
        /// Gets or sets whether the core is stopped by the STOP instruction.
        /// </summary>
        public bool Stopped { get; set; }

        /// <summary>
        /// Gets or sets the last fetched opcode.
        /// </summary>
        public ushort LastOpcode { get; set; }

        /// <summary>
        /// Gets or sets the program counter of the last instruction start.
        /// </summary>
        public uint LastInstructionProgramCounter { get; set; }

        internal int LastExceptionVector { get; set; } = -1;
        internal uint ExceptionSequence { get; private set; }

        internal int FirstExceptionVector { get; set; } = -1;

        internal uint FirstExceptionStackedProgramCounter { get; set; }

        internal ushort FirstExceptionStatusRegister { get; set; }

        internal ushort FirstExceptionOpcode { get; set; }

        internal uint FirstExceptionInstructionProgramCounter { get; set; }

        internal uint FirstExceptionD0 { get; set; }

        internal uint FirstExceptionD1 { get; set; }

        internal uint FirstExceptionA0 { get; set; }

        internal uint FirstExceptionA6 { get; set; }

        internal uint FirstExceptionA7 { get; set; }

        internal uint LastExceptionStackedProgramCounter { get; set; }

        internal ushort LastExceptionStatusRegister { get; set; }

        internal ushort LastExceptionOpcode { get; set; }

        internal uint LastExceptionInstructionProgramCounter { get; set; }

        internal uint LastExceptionD0 { get; set; }

        internal uint LastExceptionD1 { get; set; }

        internal uint LastExceptionA0 { get; set; }

        internal uint LastExceptionA6 { get; set; }

        internal uint LastExceptionA7 { get; set; }

        internal void RecordException(int vector, uint stackedProgramCounter, ushort savedStatusRegister)
        {
            if (vector < 0)
            {
                FirstExceptionVector = -1;
                FirstExceptionStackedProgramCounter = 0;
                FirstExceptionStatusRegister = 0;
                FirstExceptionOpcode = 0;
                FirstExceptionInstructionProgramCounter = 0;
                FirstExceptionD0 = 0;
                FirstExceptionD1 = 0;
                FirstExceptionA0 = 0;
                FirstExceptionA6 = 0;
                FirstExceptionA7 = 0;
            }
            else if (FirstExceptionVector < 0)
            {
                FirstExceptionVector = vector;
                FirstExceptionStackedProgramCounter = stackedProgramCounter;
                FirstExceptionStatusRegister = savedStatusRegister;
                FirstExceptionOpcode = LastOpcode;
                FirstExceptionInstructionProgramCounter = LastInstructionProgramCounter;
                FirstExceptionD0 = D[0];
                FirstExceptionD1 = D[1];
                FirstExceptionA0 = A[0];
                FirstExceptionA6 = A[6];
                FirstExceptionA7 = A[7];
            }

            ExceptionSequence++;
            // MC68060AR section 5: nested exceptions must not clear SL/SLE.
            // Capture active commands, retain prior shadows, then clear L/LE.
            if (M68060StackModeEnabled)
                M68060BusControl = (M68060BusControl & 0x5000_0000u) | ((M68060BusControl & 0xA000_0000u) >> 1);
            LastExceptionVector = vector;
            LastExceptionStackedProgramCounter = stackedProgramCounter;
            LastExceptionStatusRegister = savedStatusRegister;
            LastExceptionOpcode = LastOpcode;
            LastExceptionInstructionProgramCounter = LastInstructionProgramCounter;
            LastExceptionD0 = D[0];
            LastExceptionD1 = D[1];
            LastExceptionA0 = A[0];
            LastExceptionA6 = A[6];
            LastExceptionA7 = A[7];
        }

        internal bool M68020StackModeEnabled { get; private set; }
        internal bool M68060StackModeEnabled { get; private set; }

        internal void EnableM68060StackMode()
        {
            DisableM68020StackMode();
            M68060StackModeEnabled = true;
        }

        internal void EnableM68020StackMode()
        {
            M68060StackModeEnabled = false;
            M68020StackModeEnabled = true;
            SetStatusRegister(_statusRegister);
        }

        internal void DisableM68020StackMode()
        {
            if (!M68020StackModeEnabled)
            {
                return;
            }

            SaveActiveM68020StackPointer(_statusRegister);
            _statusRegister &= M68000StatusRegisterMask;
            M68020StackModeEnabled = false;
            A[7] = (_statusRegister & Supervisor) != 0
                ? SupervisorStackPointer
                : UserStackPointer;
        }

        /// <summary>
        /// Tests whether a status-register flag or mask is set.
        /// </summary>
        /// <param name="flag">The flag or mask to test.</param>
        /// <returns><see langword="true"/> if all bits in <paramref name="flag"/> are set.</returns>
        public bool GetFlag(ushort flag)
        {
            return (_statusRegister & flag) != 0;
        }

        /// <summary>
        /// Sets or clears a status-register flag or mask.
        /// </summary>
        /// <param name="flag">The flag or mask to update.</param>
        /// <param name="value"><see langword="true"/> to set the bits; <see langword="false"/> to clear them.</param>
        public void SetFlag(ushort flag, bool value)
        {
            if ((flag & ~ConditionCodeMask) == 0)
            {
                _statusRegister = value
                    ? (ushort)(_statusRegister | flag)
                    : (ushort)(_statusRegister & ~flag);
                return;
            }

            StatusRegister = value
                ? (ushort)(_statusRegister | flag)
                : (ushort)(_statusRegister & ~flag);
        }

        /// <summary>
        /// Resets the saved user/supervisor stack pointers and selects the active stack pointer.
        /// </summary>
        /// <param name="supervisorStackPointer">The supervisor stack pointer value.</param>
        /// <param name="userStackPointer">The user stack pointer value.</param>
        /// <param name="supervisorMode">Whether A7 should select the supervisor stack.</param>
        public void ResetStackPointers(uint supervisorStackPointer, uint userStackPointer, bool supervisorMode)
        {
            SupervisorStackPointer = supervisorStackPointer;
            UserStackPointer = userStackPointer;
            MasterStackPointer = supervisorStackPointer;
            A[7] = supervisorMode ? supervisorStackPointer : userStackPointer;
            _statusRegister = supervisorMode ? Supervisor : (ushort)0;
        }

        /// <summary>
        /// Sets A7 and the currently active saved stack pointer.
        /// </summary>
        /// <param name="stackPointer">The new active stack pointer value.</param>
        public void SetActiveStackPointer(uint stackPointer)
        {
            A[7] = stackPointer;
            if (M68020StackModeEnabled)
            {
                SetActiveM68020StackPointer(stackPointer);
                return;
            }

            if (GetFlag(Supervisor))
            {
                SupervisorStackPointer = stackPointer;
            }
            else
            {
                UserStackPointer = stackPointer;
            }
        }

        /// <summary>
        /// Sets the saved user stack pointer.
        /// </summary>
        /// <param name="stackPointer">The user stack pointer value.</param>
        public void SetUserStackPointer(uint stackPointer)
        {
            UserStackPointer = stackPointer;
            if (!GetFlag(Supervisor))
            {
                A[7] = stackPointer;
            }
        }

        /// <summary>
        /// Sets the saved interrupt stack pointer.
        /// </summary>
        /// <param name="stackPointer">The interrupt stack pointer value.</param>
        public void SetInterruptStackPointer(uint stackPointer)
        {
            SupervisorStackPointer = stackPointer;
            if (M68020StackModeEnabled && UsesInterruptStack(_statusRegister))
            {
                A[7] = stackPointer;
            }
        }

        /// <summary>
        /// Sets the saved master stack pointer.
        /// </summary>
        /// <param name="stackPointer">The master stack pointer value.</param>
        public void SetMasterStackPointer(uint stackPointer)
        {
            MasterStackPointer = stackPointer;
            if (M68020StackModeEnabled && UsesMasterStack(_statusRegister))
            {
                A[7] = stackPointer;
            }
        }

        /// <summary>
        /// Enters supervisor mode while preserving the current user stack as the active stack.
        /// </summary>
        /// <returns>The previous supervisor stack pointer, or zero if already in supervisor mode.</returns>
        public uint EnterSupervisorModeWithUserStack()
        {
            if (GetFlag(Supervisor))
            {
                return 0;
            }

            var oldSupervisorStackPointer = SupervisorStackPointer;
            UserStackPointer = A[7];
            SupervisorStackPointer = A[7];
            _statusRegister |= Supervisor;
            return oldSupervisorStackPointer;
        }

        /// <summary>
        /// Returns to user mode after <see cref="EnterSupervisorModeWithUserStack"/>.
        /// </summary>
        /// <param name="supervisorStackPointer">The supervisor stack pointer to restore.</param>
        public void ReturnToUserModeWithUserStack(uint supervisorStackPointer)
        {
            if (!GetFlag(Supervisor))
            {
                return;
            }

            UserStackPointer = A[7];
            SupervisorStackPointer = supervisorStackPointer;
            _statusRegister &= unchecked((ushort)~Supervisor);
            A[7] = UserStackPointer;
        }

        private void SetStatusRegister(ushort value)
        {
            if (M68020StackModeEnabled)
            {
                SetM68020StatusRegister(value);
                return;
            }

            // MC68060UM 3.2.2.2 / 11.1.2: M is software state, not a stack selector.
            value &= M68060StackModeEnabled ? (ushort)(M68020StatusRegisterMask & ~0x4000) : M68000StatusRegisterMask;
            var wasSupervisor = (_statusRegister & Supervisor) != 0;
            var isSupervisor = (value & Supervisor) != 0;
            if (wasSupervisor != isSupervisor)
            {
                if (wasSupervisor)
                {
                    SupervisorStackPointer = A[7];
                    A[7] = UserStackPointer;
                }
                else
                {
                    UserStackPointer = A[7];
                    A[7] = SupervisorStackPointer;
                }
            }

            _statusRegister = value;
        }

        private void SetM68020StatusRegister(ushort value)
        {
            value &= M68020StatusRegisterMask;
            SaveActiveM68020StackPointer(_statusRegister);
            _statusRegister = value;
            A[7] = GetActiveM68020StackPointer(value);
        }

        private void SaveActiveM68020StackPointer(ushort statusRegister)
        {
            if (!UsesSupervisorStack(statusRegister))
            {
                UserStackPointer = A[7];
            }
            else if (UsesMasterStack(statusRegister))
            {
                MasterStackPointer = A[7];
            }
            else
            {
                SupervisorStackPointer = A[7];
            }
        }

        private uint GetActiveM68020StackPointer(ushort statusRegister)
        {
            if (!UsesSupervisorStack(statusRegister))
            {
                return UserStackPointer;
            }

            return UsesMasterStack(statusRegister)
                ? MasterStackPointer
                : SupervisorStackPointer;
        }

        private void SetActiveM68020StackPointer(uint stackPointer)
        {
            if (!UsesSupervisorStack(_statusRegister))
            {
                UserStackPointer = stackPointer;
            }
            else if (UsesMasterStack(_statusRegister))
            {
                MasterStackPointer = stackPointer;
            }
            else
            {
                SupervisorStackPointer = stackPointer;
            }
        }

        private static bool UsesSupervisorStack(ushort statusRegister)
            => (statusRegister & Supervisor) != 0;

        private static bool UsesMasterStack(ushort statusRegister)
            => (statusRegister & (Supervisor | Master)) == (Supervisor | Master);

        private static bool UsesInterruptStack(ushort statusRegister)
            => (statusRegister & Supervisor) != 0 && (statusRegister & Master) == 0;

        /// <summary>
        /// Updates the negative and zero condition codes from a sized value.
        /// </summary>
        /// <param name="value">The value to test.</param>
        /// <param name="size">The operand size that defines the mask and sign bit.</param>
        public void SetNegativeZero(uint value, M68kOperandSize size)
        {
            var mask = Mask(size);
            var sign = SignBit(size);
            value &= mask;
            var status = _statusRegister & unchecked((ushort)~(Zero | Negative));
            if (value == 0)
            {
                status |= Zero;
            }

            if ((value & sign) != 0)
            {
                status |= Negative;
            }

            _statusRegister = (ushort)status;
        }

        /// <summary>
        /// Updates the negative, zero, overflow, and carry condition codes for a
        /// logical result of any operand size in a single status-register update.
        /// </summary>
        /// <param name="value">The result to test.</param>
        /// <param name="size">The operand size that defines the mask and sign bit.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SetSizedLogicFlags(uint value, M68kOperandSize size)
        {
            value &= Mask(size);
            var status = _statusRegister & unchecked((ushort)~(Negative | Zero | Overflow | Carry));
            if (value == 0)
            {
                status |= Zero;
            }

            if ((value & SignBit(size)) != 0)
            {
                status |= Negative;
            }

            _statusRegister = (ushort)status;
        }

        /// <summary>
        /// Updates the negative and zero condition codes from a long-sized value
        /// without the Mask/SignBit dispatch overhead.
        /// </summary>
        /// <param name="value">The 32-bit value to test.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetNegativeZeroLong(uint value)
        {
            var status = _statusRegister & unchecked((ushort)~(Zero | Negative));
            if (value == 0)
            {
                status |= Zero;
            }

            if ((value & 0x8000_0000) != 0)
            {
                status |= Negative;
            }

            _statusRegister = (ushort)status;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SetLongLogicFlags(uint value)
        {
            var status = _statusRegister & unchecked((ushort)~(Negative | Zero | Overflow | Carry));
            if (value == 0)
            {
                status |= Zero;
            }

            if ((value & 0x8000_0000) != 0)
            {
                status |= Negative;
            }

            _statusRegister = (ushort)status;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SetLongArithmeticFlags(uint value, bool overflow, bool carry)
        {
            var status = _statusRegister & unchecked((ushort)~(Negative | Zero | Overflow | Carry | Extend));
            if (value == 0)
            {
                status |= Zero;
            }

            if ((value & 0x8000_0000) != 0)
            {
                status |= Negative;
            }

            if (overflow)
            {
                status |= Overflow;
            }

            if (carry)
            {
                status |= Carry | Extend;
            }

            _statusRegister = (ushort)status;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SetLongCompareFlags(uint value, bool overflow, bool carry)
        {
            var status = _statusRegister & unchecked((ushort)~(Negative | Zero | Overflow | Carry));
            if (value == 0)
            {
                status |= Zero;
            }

            if ((value & 0x8000_0000) != 0)
            {
                status |= Negative;
            }

            if (overflow)
            {
                status |= Overflow;
            }

            if (carry)
            {
                status |= Carry;
            }

            _statusRegister = (ushort)status;
        }

        /// <summary>
        /// Gets the value mask for an operand size.
        /// </summary>
        /// <param name="size">The operand size.</param>
        /// <returns>The unsigned mask for that operand size.</returns>
        public static uint Mask(M68kOperandSize size)
        {
            return size switch
            {
                M68kOperandSize.Byte => 0xFF,
                M68kOperandSize.Word => 0xFFFF,
                _ => 0xFFFF_FFFF
            };
        }

        /// <summary>
        /// Gets the sign bit for an operand size.
        /// </summary>
        /// <param name="size">The operand size.</param>
        /// <returns>The sign bit for that operand size.</returns>
        public static uint SignBit(M68kOperandSize size)
        {
            return size switch
            {
                M68kOperandSize.Byte => 0x80,
                M68kOperandSize.Word => 0x8000,
                _ => 0x8000_0000
            };
        }

        /// <summary>
        /// Sign-extends a byte, word, or long value to 32 bits.
        /// </summary>
        /// <param name="value">The value to sign-extend.</param>
        /// <param name="size">The original operand size.</param>
        /// <returns>The 32-bit sign-extended value.</returns>
        public static uint SignExtend(uint value, M68kOperandSize size)
        {
            value &= Mask(size);
            return size switch
            {
                M68kOperandSize.Byte => (value & 0x80) != 0 ? value | 0xFFFF_FF00 : value,
                M68kOperandSize.Word => (value & 0x8000) != 0 ? value | 0xFFFF_0000 : value,
                _ => value
            };
        }
    }

    /// <summary>
    /// Exception thrown when the 68000 interpreter encounters an unsupported opcode.
    /// </summary>
    public sealed class UnsupportedM68kOpcodeException : M68kEmulationException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="UnsupportedM68kOpcodeException"/> class.
        /// </summary>
        /// <param name="opcode">The unsupported opcode.</param>
        /// <param name="programCounter">The instruction address where the opcode was fetched.</param>
        public UnsupportedM68kOpcodeException(ushort opcode, uint programCounter)
            : base($"Unsupported MC68000 opcode 0x{opcode:X4} at 0x{programCounter:X8}.")
        {
            Opcode = opcode;
            ProgramCounter = programCounter;
        }

        /// <summary>
        /// Gets the unsupported opcode.
        /// </summary>
        public ushort Opcode { get; }

        /// <summary>
        /// Gets the instruction address where the opcode was fetched.
        /// </summary>
        public uint ProgramCounter { get; }
    }

    internal sealed class M68kAddressErrorException : Exception
    {
        public static M68kAddressErrorException Instance { get; } = new M68kAddressErrorException();

        private M68kAddressErrorException()
        {
        }
    }

    internal sealed class M68kIllegalInstructionException : Exception
    {
        public static M68kIllegalInstructionException Instance { get; } = new M68kIllegalInstructionException();

        private M68kIllegalInstructionException()
        {
        }
    }

    internal class M68kInterpreterCore<TBus, TCpuDataAccess> :
        IM68kBatchCore,
        IM68kInstructionFrequencyProvider,
        IM68kJitFallbackFetchSynchronization,
        IM68000PipelineStateTransfer,
        IM68000PrefetchDiagnostics,
        IM68000InterruptRecognition
        where TBus : IM68kBus
        where TCpuDataAccess : struct, IM68kCpuDataAccess<TBus, TCpuDataAccess>
    {
        // Keep architectural progress, physical bus occupancy, and queue values
        // separate.  The compatibility accessors below deliberately preserve the
        // existing timing implementation while branch-transition work is moved to
        // these cohesive state owners.
        private sealed class M68000ExecutionTimeline
        {
            public bool InstructionCycleFloorActive;
            public long InstructionStart;
            public long InstructionFloor;
            public int PendingInternalCycles;
        }

        private sealed class M68000BusTimeline
        {
            // This is the sole authoritative cursor for physical CPU transfers.
            public long NextTransferCycle;
            public long LastReadyCycle;
            public long RetireBusCycle;
            // Some instruction microsequences poll IPL before their final,
            // irrevocable bus transfer has completed. Exception microcode may
            // not overlap that transfer even though ordinary retirement can.
            public long ExceptionEntryNotBeforeCycle;
        }

        private sealed class M68000PrefetchQueue
        {
            public uint Address;
            public ushort Word0;
            public ushort Word1;
            public long ReadyCycle0;
            public long ReadyCycle1;
            public ulong TimingToken0;
            public ulong TimingToken1;
            public bool DeferredBatchEligible0;
            public bool DeferredBatchEligible1;
            public int Count;
            public bool HasPending;
            public uint PendingAddress;
            public long PendingEarliestCycle;
            public M68kInstructionFetchPublicationPhase PendingPublicationPhase;
            public long PendingRetirementFloor = long.MinValue;
            public M68kInstructionFetchPublicationContext PendingPublicationContext;
            public long PendingVirtualRequestedCycle;
            public bool PendingBlocksInstructionEntry;
            public bool PendingAddressPhaseIssued;
            public bool ConsumeWithoutPrefetch;
            public bool SkipRetireTopUp;
        }

        // Fixed-plan batches keep the frequently-mutated pipeline/timing state
        // in one stack local. Architectural registers and SR remain live in
        // M68kCpuState; this context is committed on every batch exit.
        private struct M68000FixedBatchContext
        {
            public long Cycles;
            public uint ProgramCounter;
            public ushort LastOpcode;
            public uint LastInstructionProgramCounter;

            public bool InstructionCycleFloorActive;
            public long InstructionStart;
            public long InstructionFloor;
            public int PendingInternalCycles;

            public long NextBusCycle;
            private long _readyBusCycle;
            public ulong ReadyBusTimingToken;
            public long ReadyBusCycle
            {
                readonly get => _readyBusCycle;
                set
                {
                    _readyBusCycle = value;
                    ReadyBusTimingToken = 0;
                }
            }
            public long RetireBusCycle;
            public long ExceptionEntryNotBeforeCycle;

            public uint PrefetchAddress;
            public ushort PrefetchWord0;
            public ushort PrefetchWord1;
            public long PrefetchReadyCycle0;
            public long PrefetchReadyCycle1;
            public ulong PrefetchTimingToken0;
            public ulong PrefetchTimingToken1;
            public bool PrefetchDeferredBatchEligible0;
            public bool PrefetchDeferredBatchEligible1;
            public int PrefetchCount;
            public bool HasPendingPrefetch;
            public uint PendingPrefetchAddress;
            public long PendingPrefetchEarliestCycle;
            public bool PendingPrefetchBlocksInstructionEntry;
            public bool PendingPrefetchAddressPhaseIssued;
            public bool ConsumeWithoutPrefetch;
            public bool SkipRetirePrefetchTopUp;

            public uint ActiveInstructionProgramCounter;
            public long InstructionEntryBusCycle;
            public int InstructionEntryPrefetchCount;
            public long InstructionEntryReadyCycle0;
            public long InstructionEntryReadyCycle1;
            public M68000InterruptSample InstructionInterruptSample;
            public M68000InterruptSample LastInterruptSample;
            public long InstructionInterruptSampleCycle
            {
                readonly get => InstructionInterruptSample.Cycle;
                set => InstructionInterruptSample = new M68000InterruptSample(value);
            }
            public long LastInterruptSampleCycle
            {
                readonly get => LastInterruptSample.Cycle;
                set => LastInterruptSample = new M68000InterruptSample(value);
            }
            public int NextCpuDataAccessDelayCycles;

            public bool DirectRunFetch;
            public M68kFixedPlanRunWindow DirectRunWindow;
        }

        private struct M68000FixedPlanRunSlot
        {
            public bool Valid;
            public bool ContainsFastMemory;
            public bool HasConditionalFlow;
            public bool SinglePathLoop;
            public uint EntryProgramCounter;
            public ushort EntryWord0;
            public ushort EntryWord1;
            public uint WindowStartAddress;
            public uint WindowEndAddressExclusive;
            public byte[]? WindowMemory;
            public int WindowMemoryOffset;
            public int WindowBusTag;
            public uint[]? GenerationSource;
            public uint Generation;
            public byte InstructionCount;
            public byte SinglePathLoopStartIndex;
        }

        private struct M68000FixedPlanRunInstruction
        {
            public uint ProgramCounter;
            public ushort Opcode;
            public ushort ExtensionWord0;
            public ushort ExtensionWord1;
            public byte WordLength;
            public M68kOpcodePlanKind Kind;
            public M68kPackedOpcodePlan PackedPlan;
            public byte FallthroughIndex;
            public byte TakenIndex;
        }

        private struct M68000FixedPlanRunRegisters
        {
            public uint D0;
            public uint D1;
            public uint D2;
            public uint D3;
            public uint D4;
            public uint D5;
            public uint D6;
            public uint D7;
            public uint A0;
            public uint A1;
            public uint A2;
            public uint A3;
            public uint A4;
            public uint A5;
            public uint A6;
            public uint A7;
            public ushort StatusRegister;
        }

        private enum PlannedRetireMode : byte
        {
            Unsupported = 0,
            General,
            SequentialOneWordRefill,
            PrefetchHandled
        }

        private const int AddressErrorExceptionCycles = 50;
        private const int FixedPlanRunCacheSlotCount = 256;
        private const int FixedPlanRunMaximumInstructions = 32;
        private const byte FixedPlanRunExitIndex = byte.MaxValue;
        private const uint SubroutineSentinel = 0xFFFF_FFFC;
        private readonly IM68kBus _bus;
        private readonly TBus _typedBus;
        private readonly IM68kInstructionFetchWindowBus? _instructionFetchWindowBus;
        private readonly IM68kFixedPlanRunBus? _fixedPlanRunBus;
        private readonly IM68kFastMemoryBus? _fastMemoryBus;
        private readonly IM68kDeferredCpuInstructionTiming? _deferredCpuInstructionTiming;
        private readonly IM68kCpuBusPhaseTrace? _cpuBusPhaseTrace;
        private readonly IM68kInstructionRetirementTrace? _instructionRetirementTrace;
        private readonly IM68000BusCycleTiming? _m68000BusCycleTiming;
        private readonly M68kInstructionFrequencyMatrix _instructionFrequency;
        private readonly M68kOpcodePlanDispatch _opcodePlanDispatch;
        private readonly bool _useM68020BriefIndexedAddressing;
        private M68kInstructionFetchWindow _instructionFetchWindow;
        private readonly M68000ExecutionTimeline _executionTimeline = new();
        private readonly M68000BusTimeline _busTimeline = new();
        private readonly M68000PrefetchQueue _prefetchQueue = new();
        private readonly M68000FixedPlanRunSlot[]? _fixedPlanRunSlots;
        private readonly M68000FixedPlanRunInstruction[]? _fixedPlanRunInstructions;
        private byte _deferredCpuBusBatchAdmissionRetryInstructions;
        private uint _activeInstructionProgramCounter;
        private bool _instructionTracePending;
        private bool _processingM68000FamilyAddressError;
        private bool _addressErrorDoubleFaultHalted;
        internal bool ArchitecturalTraceEnabled { get; set; } = true;
        private uint _dataAccessStackedProgramCounter;
        private ushort? _addressErrorInstructionWord;
        private bool? _addressErrorIsWriteOverride;
        private M68kBusAccessKind _dataReadFaultAccessKind;
        private long _instructionEntryBusCycle;
        private int _instructionEntryPrefetchCount;
        private long _instructionEntryReadyCycle0;
        private long _instructionEntryReadyCycle1;
        private ulong _instructionEntryTimingToken0;
        private ulong _instructionEntryTimingToken1;
        private M68000InterruptSample _instructionInterruptSample;
        private M68000InterruptSample _lastInterruptSample;
        private int _stoppedInterruptResumeCycles;
        private ulong _cpuBusReadyTimingToken;
        private bool _hasRegisteredDeferredInterruptSamples;
        private long _instructionInterruptSampleCycle
        {
            get => _instructionInterruptSample.Cycle;
            set => _instructionInterruptSample = new M68000InterruptSample(value);
        }
        private long _lastInterruptSampleCycle
        {
            get => _lastInterruptSample.Cycle;
            set => _lastInterruptSample = new M68000InterruptSample(value);
        }
        private M68000IplPipelineState _iplPipelineState =
            M68000IplPipelineState.Reset;
        private int _nextCpuDataAccessDelayCycles;
        private bool _deferredCpuBusBatchExecutionActive;
        private bool _deferredCpuInstructionTimingStarted;
        private ulong _instructionDeferredCpuTimingDependencyToken;
        private long _instructionDeferredCpuTimingDependencyVirtualReadyCycle = -1;
        private long _instructionFetchPublicationGroup;
        private bool _plannedInterpreterCountersEnabled;
        private long _plannedFastInstructions;
        private long _plannedScalarFallbackInstructions;
        private long _plannedNopInstructions;
        private long _plannedMoveqInstructions;
        private long _plannedBranchInstructions;
        private long _plannedDbccInstructions;
        private bool _nextInstructionFollowsExpiredDbcc;
        private int _interruptEntryBranchTailAdjustmentCycles;
        private long _branchInterruptBoundaryCycle = long.MinValue;
        private long _branchInterruptRequestedCycle = long.MinValue;
        private long _branchInterruptRetireCycle = long.MinValue;
        private int _branchInterruptEntryPrefetchCount;
        private long _branchInterruptEntryBusCycle;
        private long _branchInterruptEntryReadyCycle0;
        private long _branchInterruptInstructionEntryCycle;
        private ulong _branchInterruptEntryTimingToken0;
        private ulong _branchInterruptEntryTimingToken1;
        private ulong _branchInterruptPredecessorToken;
        private bool _branchInterruptRequiresIrcGap;
        private bool _branchInterruptCapturedDuringDeferredBatch;
        private int _branchInterruptPendingInternalCycles;
        private long _plannedQuickRegisterInstructions;
        private long _plannedMoveInstructions;
        private long _plannedImmediateInstructions;
        private long _plannedImmediateBtstInstructions;
        private long _plannedRegisterArithmeticInstructions;

        // Temporary compatibility surface for the existing microsequence helpers.
        // New transition code should operate on the state owners above directly.
        private uint _prefetchAddress { get => _prefetchQueue.Address; set => _prefetchQueue.Address = value; }
        private ushort _prefetchWord0 { get => _prefetchQueue.Word0; set => _prefetchQueue.Word0 = value; }
        private ushort _prefetchWord1 { get => _prefetchQueue.Word1; set => _prefetchQueue.Word1 = value; }
        private long _prefetchCompletedCycle0 { get => _prefetchQueue.ReadyCycle0; set => _prefetchQueue.ReadyCycle0 = value; }
        private long _prefetchCompletedCycle1 { get => _prefetchQueue.ReadyCycle1; set => _prefetchQueue.ReadyCycle1 = value; }
        private ulong _prefetchTimingToken0 { get => _prefetchQueue.TimingToken0; set => _prefetchQueue.TimingToken0 = value; }
        private ulong _prefetchTimingToken1 { get => _prefetchQueue.TimingToken1; set => _prefetchQueue.TimingToken1 = value; }
        private bool _prefetchDeferredCpuBusBatchEligible0 { get => _prefetchQueue.DeferredBatchEligible0; set => _prefetchQueue.DeferredBatchEligible0 = value; }
        private bool _prefetchDeferredCpuBusBatchEligible1 { get => _prefetchQueue.DeferredBatchEligible1; set => _prefetchQueue.DeferredBatchEligible1 = value; }
        private int _prefetchCount { get => _prefetchQueue.Count; set => _prefetchQueue.Count = value; }
        private bool _hasPendingPrefetch { get => _prefetchQueue.HasPending; set => _prefetchQueue.HasPending = value; }
        private uint _pendingPrefetchAddress { get => _prefetchQueue.PendingAddress; set => _prefetchQueue.PendingAddress = value; }
        private long _pendingPrefetchEarliestCycle { get => _prefetchQueue.PendingEarliestCycle; set => _prefetchQueue.PendingEarliestCycle = value; }
        private bool _pendingPrefetchAddressPhaseIssued
        {
            get => _prefetchQueue.PendingAddressPhaseIssued;
            set => _prefetchQueue.PendingAddressPhaseIssued = value;
        }
        private M68kInstructionFetchPublicationPhase _pendingPrefetchPublicationPhase
        {
            get => _prefetchQueue.PendingPublicationPhase;
            set => _prefetchQueue.PendingPublicationPhase = value;
        }
        private long _pendingPrefetchRetirementFloor
        {
            get => _prefetchQueue.PendingRetirementFloor;
            set => _prefetchQueue.PendingRetirementFloor = value;
        }
        private M68kInstructionFetchPublicationContext _pendingPrefetchPublicationContext
        {
            get => _prefetchQueue.PendingPublicationContext;
            set => _prefetchQueue.PendingPublicationContext = value;
        }
        private long _pendingPrefetchVirtualRequestedCycle
        {
            get => _prefetchQueue.PendingVirtualRequestedCycle;
            set => _prefetchQueue.PendingVirtualRequestedCycle = value;
        }
        private bool _pendingPrefetchBlocksInstructionEntry
        {
            get => _prefetchQueue.PendingBlocksInstructionEntry;
            set => _prefetchQueue.PendingBlocksInstructionEntry = value;
        }
        private bool _consumeWithoutPrefetch { get => _prefetchQueue.ConsumeWithoutPrefetch; set => _prefetchQueue.ConsumeWithoutPrefetch = value; }
        private bool _skipRetirePrefetchTopUp { get => _prefetchQueue.SkipRetireTopUp; set => _prefetchQueue.SkipRetireTopUp = value; }

        private long _cpuBusCycle { get => _busTimeline.NextTransferCycle; set => _busTimeline.NextTransferCycle = value; }
        private long _cpuBusReadyCycle
        {
            get => _busTimeline.LastReadyCycle;
            set
            {
                _busTimeline.LastReadyCycle = value;
                _cpuBusReadyTimingToken = 0;
            }
        }
        private long _cpuRetireBusCycle { get => _busTimeline.RetireBusCycle; set => _busTimeline.RetireBusCycle = value; }
        private long _exceptionEntryNotBeforeCycle { get => _busTimeline.ExceptionEntryNotBeforeCycle; set => _busTimeline.ExceptionEntryNotBeforeCycle = value; }

        private bool _instructionCycleFloorActive { get => _executionTimeline.InstructionCycleFloorActive; set => _executionTimeline.InstructionCycleFloorActive = value; }
        private long _instructionCycleStart { get => _executionTimeline.InstructionStart; set => _executionTimeline.InstructionStart = value; }
        private long _instructionCycleFloor { get => _executionTimeline.InstructionFloor; set => _executionTimeline.InstructionFloor = value; }
        private int _pendingInternalCycles { get => _executionTimeline.PendingInternalCycles; set => _executionTimeline.PendingInternalCycles = value; }

        public M68kInterpreterCore(
            TBus bus,
            TCpuDataAccess cpuDataAccess,
            M68kOpcodePlanDispatch opcodePlanDispatch = M68kOpcodePlanDispatch.KindTable)
            : this(bus, cpuDataAccess, new M68kCpuState(), opcodePlanDispatch: opcodePlanDispatch)
        {
        }

        internal M68kInterpreterCore(
            TBus bus,
            TCpuDataAccess cpuDataAccess,
            M68kCpuState state,
            M68kInstructionFrequencyMatrix? instructionFrequency = null,
            bool enableInstructionFetchWindow = true,
            bool enableCpuBusPhaseTrace = true,
            bool enableOpcodePlan = true,
            M68kOpcodePlanDispatch opcodePlanDispatch = M68kOpcodePlanDispatch.KindTable,
            bool useM68020BriefIndexedAddressing = false)
        {
            _typedBus = bus ?? throw new ArgumentNullException(nameof(bus));
            _bus = bus;
            _ = cpuDataAccess;
            _instructionFetchWindowBus = enableInstructionFetchWindow
                ? bus as IM68kInstructionFetchWindowBus
                : null;
            _fixedPlanRunBus = enableInstructionFetchWindow
                ? bus as IM68kFixedPlanRunBus
                : null;
            _fastMemoryBus = bus as IM68kFastMemoryBus;
            _deferredCpuInstructionTiming = bus as IM68kDeferredCpuInstructionTiming;
            _m68000BusCycleTiming = bus as IM68000BusCycleTiming;
            _cpuBusPhaseTrace = enableCpuBusPhaseTrace &&
                bus is IM68kCpuBusPhaseTrace { CpuBusPhaseTracingEnabled: true } trace
                    ? trace
                    : null;
            _instructionRetirementTrace =
                bus as IM68kInstructionRetirementTrace;
            _instructionFetchWindow = M68kInstructionFetchWindow.Empty;
            State = state ?? throw new ArgumentNullException(nameof(state));
            _instructionFrequency = instructionFrequency ?? new M68kInstructionFrequencyMatrix();
            _opcodePlanDispatch = enableOpcodePlan ? opcodePlanDispatch : M68kOpcodePlanDispatch.Scalar;
            _useM68020BriefIndexedAddressing = useM68020BriefIndexedAddressing;
            if (_fixedPlanRunBus != null && _opcodePlanDispatch != M68kOpcodePlanDispatch.Scalar)
            {
                _fixedPlanRunSlots = new M68000FixedPlanRunSlot[FixedPlanRunCacheSlotCount];
                _fixedPlanRunInstructions = new M68000FixedPlanRunInstruction[
                    FixedPlanRunCacheSlotCount * FixedPlanRunMaximumInstructions];
            }
        }

        public M68kCpuState State { get; }

        // The 040 reuses integer semantics, but owns instruction fetching.
        // Leave null for every normal 68000/010 and JIT fallback instance.
        internal Func<ushort>? ExternalInstructionWordReader { private get; init; }

        internal bool InstructionFrequencyEnabled
        {
            get => _instructionFrequency.Enabled;
            set => _instructionFrequency.Enabled = value;
        }

        internal M68kInstructionFrequencySnapshot CaptureInstructionFrequency()
            => _instructionFrequency.CaptureSnapshot();

        internal void ResetInstructionFrequency()
            => _instructionFrequency.Reset();

        internal bool PlannedInterpreterCountersEnabled
        {
            get => _plannedInterpreterCountersEnabled;
            set => _plannedInterpreterCountersEnabled = value;
        }

        internal M68kPlannedInterpreterCounters CapturePlannedInterpreterCounters()
            => _plannedInterpreterCountersEnabled
                ? new M68kPlannedInterpreterCounters(
                    _plannedFastInstructions,
                    _plannedScalarFallbackInstructions,
                    _plannedNopInstructions,
                    _plannedMoveqInstructions,
                    _plannedBranchInstructions,
                    _plannedDbccInstructions,
                    _plannedQuickRegisterInstructions,
                    _plannedMoveInstructions,
                    _plannedImmediateInstructions,
                    _plannedImmediateBtstInstructions,
                    _plannedRegisterArithmeticInstructions)
                : M68kPlannedInterpreterCounters.Empty;

        internal void ResetPlannedInterpreterCounters()
        {
            _plannedFastInstructions = 0;
            _plannedScalarFallbackInstructions = 0;
            _plannedNopInstructions = 0;
            _plannedMoveqInstructions = 0;
            _plannedBranchInstructions = 0;
            _plannedDbccInstructions = 0;
            _plannedQuickRegisterInstructions = 0;
            _plannedMoveInstructions = 0;
            _plannedImmediateInstructions = 0;
            _plannedImmediateBtstInstructions = 0;
            _plannedRegisterArithmeticInstructions = 0;
        }

        bool IM68kInstructionFrequencyProvider.InstructionFrequencyEnabled
        {
            get => InstructionFrequencyEnabled;
            set => InstructionFrequencyEnabled = value;
        }

        M68kInstructionFrequencySnapshot IM68kInstructionFrequencyProvider.CaptureInstructionFrequency()
            => CaptureInstructionFrequency();

        void IM68kInstructionFrequencyProvider.ResetInstructionFrequency()
            => ResetInstructionFrequency();

        public void Dispose()
        {
        }

        internal int ExecuteInstructions(int maxInstructions, long? targetCycle, IM68kInstructionBoundary boundary)
        {
            ArgumentNullException.ThrowIfNull(boundary);
            var instructions = 0;
            var busAccessBatchBoundary = boundary as IM68kBusAccessTraceBatchBoundary;
            var pureCpuTraceBatchBoundary = boundary as IM68kPureCpuTraceBatchBoundary;
            var fastBatchAdmissionPending =
                _opcodePlanDispatch != M68kOpcodePlanDispatch.Scalar &&
                targetCycle.HasValue &&
                !_instructionFrequency.Enabled &&
                busAccessBatchBoundary != null;
            var conservativeBatchAdmissionPending =
                fastBatchAdmissionPending &&
                boundary is IM68kConservativeBusAccessBatchBoundary;
            var conservativeBatchBranchRetryAvailable =
                conservativeBatchAdmissionPending;
            var fixedPlanRunAdmissionEnabled =
                _fixedPlanRunBus != null &&
                _fixedPlanRunSlots != null &&
                _fixedPlanRunInstructions != null &&
                _cpuBusPhaseTrace == null &&
                _opcodePlanDispatch != M68kOpcodePlanDispatch.Scalar &&
                targetCycle.HasValue &&
                !_instructionFrequency.Enabled &&
                pureCpuTraceBatchBoundary != null;
            var fastMemoryRunAdmissionEnabled =
                _fixedPlanRunBus != null &&
                _fastMemoryBus != null &&
                _fixedPlanRunSlots != null &&
                _fixedPlanRunInstructions != null &&
                _cpuBusPhaseTrace == null &&
                _opcodePlanDispatch != M68kOpcodePlanDispatch.Scalar &&
                targetCycle.HasValue &&
                !_instructionFrequency.Enabled &&
                busAccessBatchBoundary != null;
            var cachedRunAdmissionRetryInstructions = 0;
            while (!State.Halted &&
                instructions < maxInstructions &&
                (!targetCycle.HasValue || State.Cycles < targetCycle.Value))
            {
                if (State.Stopped &&
                    targetCycle.HasValue &&
                    boundary is IM68kStoppedCpuFastForwardBoundary stoppedBoundary)
                {
                    if (!stoppedBoundary.TryFastForwardStoppedInstruction(State, targetCycle.Value, out _))
                    {
                        break;
                    }

                    instructions++;
                    continue;
                }

                if (CanAttemptDeferredCpuBusBatch(maxInstructions - instructions) &&
                    TryExecuteDeferredCpuBusBatch(
                    maxInstructions - instructions,
                    targetCycle,
                    boundary,
                    out var batchInstructions))
                {
                    instructions += batchInstructions;
                    continue;
                }

                if (cachedRunAdmissionRetryInstructions != 0)
                {
                    cachedRunAdmissionRetryInstructions--;
                }
                else if ((fixedPlanRunAdmissionEnabled || fastMemoryRunAdmissionEnabled) &&
                    _prefetchCount > 0 &&
                    _prefetchAddress == State.ProgramCounter)
                {
                    if (!_hasPendingPrefetch &&
                        IsFixedPlanRunEntryOpcode(
                            _prefetchWord0,
                            allowFastMemory: _fastMemoryBus != null) &&
                        TryExecuteCachedFixedPlanGraph(
                            maxInstructions - instructions,
                            targetCycle,
                            boundary,
                            out var cachedRunInstructions))
                    {
                        instructions += cachedRunInstructions;
                        continue;
                    }

                    // Cache admission is deliberately one-shot until a cached
                    // run has actually executed. Hardware-bound execution
                    // re-enters this method at the next boundary, while
                    // generic or memory-heavy batches avoid paying a probe on
                    // every unsupported instruction. A fast-memory bus keeps
                    // its admission alive across the whole call, so back the
                    // probe off for a bounded instruction window instead of
                    // rescanning the window on every scalar instruction.
                    if (!_hasPendingPrefetch)
                    {
                        fixedPlanRunAdmissionEnabled = false;
                        cachedRunAdmissionRetryInstructions =
                            CachedFixedPlanRunAdmissionRetryInstructionCount;
                    }

                    if (fastBatchAdmissionPending &&
                        TryExecuteFixedPlanBatch(
                            maxInstructions - instructions,
                            targetCycle,
                            busAccessBatchBoundary!,
                            out var fixedPlanInstructions))
                    {
                        instructions += fixedPlanInstructions;
                        continue;
                    }

                    fastBatchAdmissionPending = false;
                }

                if (fastBatchAdmissionPending &&
                    _prefetchCount > 0 &&
                    _prefetchAddress == State.ProgramCounter)
                {
                    // A physically accurate reset/retirement path can leave
                    // only IR queued after the first instruction. Keep the
                    // one-shot admission open until IRC arrives; a fixed-plan
                    // pair cannot be classified safely from a single word.
                    fastBatchAdmissionPending = _prefetchCount < 2;
                }

                if (conservativeBatchAdmissionPending &&
                    _prefetchCount > 0 &&
                    _prefetchAddress == State.ProgramCounter)
                {
                    if (_prefetchCount >= 2 &&
                        TryExecuteFixedPlanBatch(
                            maxInstructions - instructions,
                            targetCycle,
                            busAccessBatchBoundary!,
                            out var conservativeBatchInstructions,
                            conservativeLoopOnly: true))
                    {
                        instructions += conservativeBatchInstructions;
                        conservativeBatchAdmissionPending = false;
                        continue;
                    }

                    // Permit one scalar short branch to reveal the head of a
                    // two-word NOP/BRA loop, then stop probing if the stream
                    // still is not eligible.
                    var retryAfterShortBranch =
                        conservativeBatchBranchRetryAvailable &&
                        _prefetchCount == 2 &&
                        M68kOpcodePlanTable.Kinds[_prefetchWord0] ==
                            M68kOpcodePlanKind.ShortUnconditionalBranch;
                    if (retryAfterShortBranch)
                    {
                        conservativeBatchBranchRetryAvailable = false;
                    }

                    conservativeBatchAdmissionPending =
                        _prefetchCount < 2 || retryAfterShortBranch;
                }

                if (!boundary.BeforeInstruction())
                {
                    break;
                }

                var previousCycle = State.Cycles;
                ExecuteSingleInstruction();
                boundary.AfterInstruction(previousCycle, State.Cycles);
                instructions++;
            }

            return instructions;
        }

        public M68000PrefetchDiagnosticState CapturePrefetchDiagnosticState()
            => new(
                State.ProgramCounter,
                State.Cycles,
                _prefetchAddress,
                _prefetchCount,
                _prefetchWord0,
                _prefetchWord1,
                _prefetchCompletedCycle0,
                _prefetchCompletedCycle1,
                _cpuBusCycle,
                _cpuRetireBusCycle,
                _instructionCycleStart,
                _instructionCycleFloor,
                _pendingInternalCycles,
                _skipRetirePrefetchTopUp,
                _hasPendingPrefetch,
                _pendingPrefetchAddress,
                _pendingPrefetchEarliestCycle,
                _pendingPrefetchPublicationPhase,
                _pendingPrefetchVirtualRequestedCycle,
                _pendingPrefetchPublicationContext.Group,
                _pendingPrefetchPublicationContext.EntryBusCycle,
                _pendingPrefetchBlocksInstructionEntry,
                _exceptionEntryNotBeforeCycle,
                _interruptEntryBranchTailAdjustmentCycles,
                _branchInterruptBoundaryCycle,
                _branchInterruptRequestedCycle,
                _branchInterruptRetireCycle,
                _branchInterruptEntryPrefetchCount,
                _branchInterruptEntryBusCycle,
                _branchInterruptEntryReadyCycle0,
                _branchInterruptInstructionEntryCycle,
                _iplPipelineState,
                _lastInterruptSampleCycle,
                _branchInterruptEntryTimingToken0,
                _branchInterruptEntryTimingToken1,
                _branchInterruptPredecessorToken,
                _branchInterruptRequiresIrcGap,
                _branchInterruptCapturedDuringDeferredBatch,
                _branchInterruptPendingInternalCycles)
            {
                PendingPrefetchAddressPhaseIssued =
                    _pendingPrefetchAddressPhaseIssued
            };

        int IM68kBatchCore.ExecuteInstructions(int maxInstructions, long? targetCycle, IM68kInstructionBoundary boundary)
            => ExecuteInstructions(maxInstructions, targetCycle, boundary);

        public int ExecuteInstruction()
            => ExecuteSingleInstruction();

        private int ExecuteSingleInstruction()
        {
            if (State.Halted || State.Stopped)
            {
                State.Cycles++;
                return 1;
            }

            if (_deferredCpuBusBatchExecutionActive &&
                _prefetchCount == 0 &&
                _hasPendingPrefetch &&
                _pendingPrefetchAddress == State.ProgramCounter &&
                _pendingPrefetchBlocksInstructionEntry)
            {
                State.Cycles = Math.Max(
                    State.Cycles,
                    _pendingPrefetchEarliestCycle);
            }

            var startCycles = State.Cycles;
            BeginInstructionCycleFloor(startCycles);
            try
            {
                if (_deferredCpuBusBatchExecutionActive &&
                    !EnsureDeferredCpuBusBatchPrefetchReady())
                {
                    throw new InvalidOperationException(
                        "Deferred CPU batch prefetch eligibility changed after instruction entry.");
                }

                if ((State.ProgramCounter & 1) != 0)
                {
                    ThrowOddInstructionFetchAddress(State.ProgramCounter);
                }

                var result = ExecuteInstructionBody(startCycles);
                _instructionCycleFloorActive = false;
                return result;
            }
            catch (M68kAddressErrorException)
            {
                _instructionCycleFloorActive = false;
                return CompleteInstruction(startCycles);
            }
            catch (M68kIllegalInstructionException)
            {
                _instructionCycleFloorActive = false;
                return CompleteInstruction(startCycles);
            }
            catch (M68kInstructionFetchInterruptedException interrupted)
            {
                _instructionCycleFloorActive = false;
                _branchInterruptBoundaryCycle = interrupted.BoundaryCycle;
                _branchInterruptRequestedCycle = interrupted.RequestedCycle;
                _branchInterruptRetireCycle = _cpuRetireBusCycle;
                _branchInterruptEntryPrefetchCount =
                    interrupted.PublicationContext.EntryPrefetchCount;
                _branchInterruptEntryBusCycle =
                    interrupted.PublicationContext.EntryBusCycle;
                _branchInterruptEntryReadyCycle0 =
                    interrupted.PublicationContext.EntryReadyCycle0;
                _branchInterruptInstructionEntryCycle =
                    interrupted.PublicationContext.InstructionEntryCycle;
                _branchInterruptEntryTimingToken0 =
                    interrupted.PublicationContext.EntryTimingToken0;
                _branchInterruptEntryTimingToken1 =
                    interrupted.PublicationContext.EntryTimingToken1;
                _branchInterruptPredecessorToken =
                    interrupted.PublicationContext.PredecessorToken;
                _branchInterruptRequiresIrcGap =
                    interrupted.PublicationContext.RequiresIrcGap;
                _branchInterruptCapturedDuringDeferredBatch =
                    interrupted.PublicationContext.CapturedDuringDeferredBatch;
                _branchInterruptPendingInternalCycles =
                    interrupted.PublicationContext.PendingInternalCycles;
                _interruptEntryBranchTailAdjustmentCycles =
                    (interrupted.RetainedCommittedTargetPair
                        ? M68000BranchInterruptTransition
                            .GetCommittedTargetPairExceptionEntryAdjustment()
                        : M68000BranchInterruptTransition.GetExceptionEntryAdjustment(
                            _prefetchCount,
                            _prefetchCompletedCycle0,
                            interrupted.BoundaryCycle,
                            interrupted.PublicationContext.EntryPrefetchCount,
                            interrupted.PublicationContext.EntryReadyCycle0)) +
                    interrupted.PendingBranchControlCycles;
                _instructionInterruptSampleCycle = interrupted.BoundaryCycle;
                // The taken-branch cycle count is a completion floor for the
                // normal refill sequence.  If IPL recognition cancels the
                // still-ungranted target read, that future microsequence no
                // longer exists.  Retire at the recognition boundary while
                // retaining the frozen completion of any transfer already
                // committed before it.
                var interruptedRetirement =
                    M68000BranchInterruptTransition.GetInterruptedRetirement(
                    _cpuRetireBusCycle,
                    interrupted.BoundaryCycle);
                _instructionCycleFloor = interruptedRetirement.InternalRetireCycle;
                _cpuBusCycle = Math.Max(
                    _cpuBusCycle,
                    interruptedRetirement.PhysicalTailCycle);
                _cpuBusReadyCycle = Math.Max(
                    _cpuBusReadyCycle,
                    interruptedRetirement.PhysicalTailCycle);
                _cpuRetireBusCycle = interruptedRetirement.InternalRetireCycle;
                State.Cycles = Math.Max(
                    _instructionCycleStart,
                    interruptedRetirement.InternalRetireCycle);
                _skipRetirePrefetchTopUp = true;
                return CompleteInstruction(startCycles);
            }
        }

        private const int DeferredCpuBusBatchNoTargetInstructionLimit = 256;
        private const byte DeferredCpuBusBatchAdmissionRetryInstructionCount = 24;
        // A short chip-visible batch predicts poor locality. Amortize the next
        // admission scan across enough scalar instructions to cover its cost.
        private const byte DeferredCpuBusBatchShortChipExitAdmissionRetryInstructionCount = 160;
        private const int DeferredCpuBusBatchShortChipExitInstructionLimit = 3;
        // A failed cached fixed-plan-run probe rescans the whole run window.
        // Amortize the next probe across enough scalar instructions to cover
        // that scan instead of paying it on every unsupported instruction.
        private const int CachedFixedPlanRunAdmissionRetryInstructionCount = 24;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanAttemptDeferredCpuBusBatch(int maxInstructions)
        {
            if (_deferredCpuBusBatchAdmissionRetryInstructions != 0)
            {
                _deferredCpuBusBatchAdmissionRetryInstructions--;
                return false;
            }

            return _deferredCpuInstructionTiming != null &&
                (State.StatusRegister & M68kCpuState.Trace) == 0 &&
                maxInstructions > 1 &&
                !State.Halted &&
                !State.Stopped &&
                IsCurrentPrefetchDeferredCpuBusBatchEligible();
        }

        private bool TryExecuteDeferredCpuBusBatch(
            int maxInstructions,
            long? targetCycle,
            IM68kInstructionBoundary boundary,
            out int executedInstructions)
        {
            executedInstructions = 0;
            var deferredCpuInstructionTiming = _deferredCpuInstructionTiming;
            var boundaryIsNoOp = ReferenceEquals(boundary, NoOpInstructionBoundary.Instance);
            var deferredBatchBoundary = boundaryIsNoOp
                ? null
                : boundary as IM68kDeferredCpuBusBatchBoundary;
            if ((!boundaryIsNoOp && deferredBatchBoundary == null) ||
                (deferredBatchBoundary != null &&
                    !deferredBatchBoundary.TryPrepareDeferredCpuBusBatch(State)))
            {
                return false;
            }

            var currentCycle = State.Cycles;
            var allowChipInstructionFetchEpoch =
                !IsMemoryFormMoveOpcode(_prefetchWord0) &&
                !IsDeferredCpuBatchControlFlowOpcode(_prefetchWord0) &&
                (_prefetchCount < 2 ||
                    !IsDeferredCpuBatchControlFlowOpcode(_prefetchWord1));
            var chipInstructionFetchPreflightAddress = _hasPendingPrefetch
                ? _pendingPrefetchAddress
                : _prefetchAddress + (uint)(_prefetchCount * 2);
            var chipInstructionFetchPreflightCycle = _hasPendingPrefetch
                ? Math.Max(_pendingPrefetchEarliestCycle, _cpuBusCycle)
                : Math.Max(currentCycle, _cpuBusCycle);
            if (!deferredCpuInstructionTiming!.TryBeginDeferredCpuBusBatch(
                State,
                currentCycle,
                targetCycle,
                allowChipInstructionFetchEpoch,
                chipInstructionFetchPreflightAddress,
                chipInstructionFetchPreflightCycle,
                out var batchTargetCycle,
                out _))
            {
                _deferredCpuBusBatchAdmissionRetryInstructions =
                    deferredCpuInstructionTiming.UsesExtendedChipVisibleAdmissionRetry
                        ? DeferredCpuBusBatchShortChipExitAdmissionRetryInstructionCount
                        : DeferredCpuBusBatchAdmissionRetryInstructionCount;
                return false;
            }

            var batchStartCycle = currentCycle;
            var reason = M68kDeferredCpuBusBatchExitReason.Completed;
            var completedWithoutException = false;
            var batchExecutionStarted = false;
            var skippedInstructionFlushes = 0;
            _deferredCpuBusBatchExecutionActive = true;
            try
            {
                if (deferredBatchBoundary != null)
                {
                    batchTargetCycle = Math.Clamp(
                        deferredBatchBoundary.ClampDeferredCpuBusBatchTarget(State, batchTargetCycle),
                        currentCycle + 1,
                        batchTargetCycle);
                }

                while (executedInstructions < maxInstructions &&
                    !State.Halted &&
                    !State.Stopped &&
                    State.Cycles < batchTargetCycle)
                {
                    if (!CanEnterDeferredCpuBusBatchInstruction())
                    {
                        reason = M68kDeferredCpuBusBatchExitReason.PcLeftFastWindow;
                        break;
                    }

                    if (executedInstructions == 0)
                    {
                        deferredCpuInstructionTiming.BeginDeferredCpuBusBatchExecution();
                        batchExecutionStarted = true;
                    }

                    ExecuteSingleInstruction();

                    executedInstructions++;
                    if (deferredCpuInstructionTiming.RequiresControlFlowBatchBoundary &&
                        IsDeferredCpuBatchControlFlowOpcode(State.LastOpcode))
                    {
                        reason = M68kDeferredCpuBusBatchExitReason.PcLeftFastWindow;
                        break;
                    }
                    if (targetCycle.HasValue &&
                        deferredCpuInstructionTiming.IsDeferredCpuBusBatchActive &&
                        !deferredCpuInstructionTiming.CanContinueDeferredCpuBusBatch(
                            State.Cycles,
                            batchTargetCycle,
                            Math.Max(
                                _instructionDeferredCpuTimingDependencyToken,
                                Math.Max(
                                    _prefetchTimingToken0,
                                    _prefetchTimingToken1)),
                            out _))
                    {
                        if (deferredCpuInstructionTiming.TryTrimDeferredCpuInstructionFetchSuffix(
                                _instructionDeferredCpuTimingDependencyToken,
                                out var trimmedFetch))
                        {
                            TrimDeferredPrefetchQueueSuffix(in trimmedFetch);
                        }

                        var synchronizedCycle = State.Cycles;
                        var checkpointRequest = new M68kDeferredCpuBusCheckpointRequest(
                            _instructionDeferredCpuTimingDependencyToken,
                            _instructionDeferredCpuTimingDependencyVirtualReadyCycle,
                            Math.Max(
                                _instructionDeferredCpuTimingDependencyToken,
                                Math.Max(
                                    _prefetchTimingToken0,
                                    _prefetchTimingToken1)),
                            _instructionDeferredCpuTimingDependencyToken,
                            _prefetchTimingToken0,
                            _prefetchTimingToken1,
                            _hasPendingPrefetch,
                            _pendingPrefetchVirtualRequestedCycle,
                            _pendingPrefetchPublicationContext.PredecessorToken,
                            _pendingPrefetchPublicationContext.RequiresIrcGap)
                        {
                            LastInterruptSampleToken = _lastInterruptSample.DeferredFetchToken,
                            InstructionInterruptSampleToken = _instructionInterruptSample.DeferredFetchToken
                        };
                        var checkpoint = deferredCpuInstructionTiming.SynchronizeDeferredCpuBusBatchTiming(
                            ref synchronizedCycle,
                            in checkpointRequest);
                        ApplyDeferredCpuBusCheckpoint(
                            synchronizedCycle,
                            in checkpointRequest,
                            in checkpoint,
                            finalBoundary: false);
                    }

                    if (deferredCpuInstructionTiming.IsDeferredCpuBusBatchActive)
                    {
                        skippedInstructionFlushes++;
                    }

                    if (!deferredCpuInstructionTiming.IsDeferredCpuBusBatchActive)
                    {
                        reason = M68kDeferredCpuBusBatchExitReason.ChipVisibleAccess;
                        break;
                    }

                    if (State.Halted || State.Stopped)
                    {
                        reason = M68kDeferredCpuBusBatchExitReason.HaltedOrStopped;
                        break;
                    }

                    if (State.Cycles >= batchTargetCycle)
                    {
                        reason = M68kDeferredCpuBusBatchExitReason.TargetCycle;
                        break;
                    }
                }

                if (executedInstructions >= maxInstructions)
                {
                    reason = M68kDeferredCpuBusBatchExitReason.MaxInstructions;
                }

                completedWithoutException = true;
                return executedInstructions > 0;
            }
            catch
            {
                reason = M68kDeferredCpuBusBatchExitReason.Exception;
                throw;
            }
            finally
            {
                var accountedInstructions = executedInstructions;
                if (batchExecutionStarted && accountedInstructions == 0)
                {
                    // The first instruction entered the core but escaped through a host exception.
                    accountedInstructions = 1;
                }

                if (accountedInstructions > 0)
                {
                    deferredCpuInstructionTiming.CompleteDeferredCpuBusBatchExecution(
                        accountedInstructions,
                        skippedInstructionFlushes);
                }

                if (deferredCpuInstructionTiming.IsDeferredCpuBusBatchActive)
                {
                    var trimmedCancellableFetchSuffix = false;
                    if ((reason is M68kDeferredCpuBusBatchExitReason.MaxInstructions or
                            M68kDeferredCpuBusBatchExitReason.TargetCycle or
                            M68kDeferredCpuBusBatchExitReason.Completed) &&
                        deferredCpuInstructionTiming.TryTrimDeferredCpuInstructionFetchSuffix(
                            _instructionDeferredCpuTimingDependencyToken,
                            out var trimmedFetch))
                    {
                        TrimDeferredPrefetchQueueSuffix(in trimmedFetch);
                        trimmedCancellableFetchSuffix = true;
                    }

                    // A data-bus transfer may consume the last completed prefetch
                    // and leave only its cancellable ROM/Fast successor. Scalar
                    // retirement materializes that first word before returning;
                    // normalize the same empty-queue shape at any clean batch
                    // boundary. The eligibility check prevents a Chip RAM fetch.
                    var hasEmptyPendingPrefetch =
                        _prefetchCount == 0 &&
                        _hasPendingPrefetch &&
                        _pendingPrefetchAddress == State.ProgramCounter;
                    var mustMaterializeEmptyPrefetch =
                        !trimmedCancellableFetchSuffix &&
                        hasEmptyPendingPrefetch &&
                        reason == M68kDeferredCpuBusBatchExitReason.Completed;
                    if (!trimmedCancellableFetchSuffix &&
                        (reason == M68kDeferredCpuBusBatchExitReason.Completed ||
                            mustMaterializeEmptyPrefetch) &&
                        completedWithoutException &&
                        !State.Halted &&
                        !State.Stopped &&
                        !EnsureDeferredCpuBusBatchPrefetchReady())
                    {
                        reason = M68kDeferredCpuBusBatchExitReason.PcLeftFastWindow;
                    }
                    else if (mustMaterializeEmptyPrefetch && _prefetchCount != 0)
                    {
                        // Match scalar retirement after materializing the empty
                        // queue: the completed transfer occupies the bus tail,
                        // and the following word remains cancellable.
                        var retireCycle = _cpuBusCycle -
                            (_m68000BusCycleTiming?.M68000BusCycleStartDelay ?? 0);
                        State.Cycles = Math.Max(State.Cycles, retireCycle);
                        _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, retireCycle);
                        TopUpPrefetchAtRetirement();
                    }

                    var synchronizedCycle = State.Cycles;
                    var checkpointRequest = new M68kDeferredCpuBusCheckpointRequest(
                        _instructionDeferredCpuTimingDependencyToken,
                        _instructionDeferredCpuTimingDependencyVirtualReadyCycle,
                        Math.Max(
                            _instructionDeferredCpuTimingDependencyToken,
                            Math.Max(
                                _prefetchTimingToken0,
                                _prefetchTimingToken1)),
                        _instructionDeferredCpuTimingDependencyToken,
                        _prefetchTimingToken0,
                        _prefetchTimingToken1,
                        _hasPendingPrefetch,
                        _pendingPrefetchVirtualRequestedCycle,
                        _pendingPrefetchPublicationContext.PredecessorToken,
                        _pendingPrefetchPublicationContext.RequiresIrcGap)
                    {
                        LastInterruptSampleToken = _lastInterruptSample.DeferredFetchToken,
                        InstructionInterruptSampleToken = _instructionInterruptSample.DeferredFetchToken
                    };
                    var checkpoint = deferredCpuInstructionTiming.SynchronizeDeferredCpuBusBatchTiming(
                        ref synchronizedCycle,
                        in checkpointRequest);
                    ApplyDeferredCpuBusCheckpoint(
                        synchronizedCycle,
                        in checkpointRequest,
                        in checkpoint,
                        finalBoundary: true);

                    var cycle = State.Cycles;
                    deferredCpuInstructionTiming.EndDeferredCpuBusBatch(ref cycle, reason);
                    if (State.Cycles < cycle)
                    {
                        State.Cycles = cycle;
                    }
                }

                ResolveDeferredInterruptSamples();
                if (completedWithoutException &&
                    deferredBatchBoundary != null &&
                    executedInstructions > 0)
                {
                    deferredBatchBoundary.AfterDeferredCpuBusBatch(
                        batchStartCycle,
                        State.Cycles,
                        executedInstructions);
                }

                if (reason == M68kDeferredCpuBusBatchExitReason.ChipVisibleAccess &&
                    accountedInstructions <= DeferredCpuBusBatchShortChipExitInstructionLimit)
                {
                    _deferredCpuBusBatchAdmissionRetryInstructions =
                        deferredCpuInstructionTiming.UsesExtendedChipVisibleAdmissionRetry
                            ? DeferredCpuBusBatchShortChipExitAdmissionRetryInstructionCount
                            : DeferredCpuBusBatchAdmissionRetryInstructionCount;
                }

                _deferredCpuBusBatchExecutionActive = false;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsDeferredCpuBatchControlFlowOpcode(ushort opcode)
            => (opcode & 0xF000) == 0x6000 ||
                (opcode & 0xF0F8) == 0x50C8 ||
                (opcode & 0xFFC0) is 0x4E80 or 0x4EC0 ||
                opcode is 0x4E73 or 0x4E74 or 0x4E75 or 0x4E77;

        private void ApplyDeferredCpuBusCheckpoint(
            long synchronizedCycle,
            in M68kDeferredCpuBusCheckpointRequest checkpointRequest,
            in M68kDeferredCpuBusCheckpoint checkpoint,
            bool finalBoundary)
        {
            if (checkpoint.RebaseCpuTimeline)
            {
                // A deferred Chip-fetch batch has committed its physical
                // transfers inside Agnus already.  Its speculative core
                // timeline can be ahead of the CPU-visible checkpoint, so
                // replace the three CPU cursors as one coherent snapshot.
                State.Cycles = synchronizedCycle;
            }
            else
            {
                State.Cycles = Math.Max(State.Cycles, synchronizedCycle);
            }

            // Samples can refer to a consumed fetch rather than either queued
            // word. Resolve by the identity echoed by replay, never by a cycle
            // coincidence or by the checkpoint's later retirement cursor.
            _lastInterruptSample = _lastInterruptSample.ResolveDeferredFetch(
                checkpoint.LastInterruptSampleResolution);
            _instructionInterruptSample = _instructionInterruptSample.ResolveDeferredFetch(
                checkpoint.InstructionInterruptSampleResolution);
            RegisterDeferredInterruptSamples();
            if ((checkpoint.ResolvedQueueMask & 1) != 0 &&
                _prefetchTimingToken0 == checkpointRequest.QueueToken0)
            {
                _prefetchCompletedCycle0 = checkpoint.QueueReadyCycle0;
                if (_prefetchCount == 1)
                {
                    _prefetchCompletedCycle1 = checkpoint.QueueReadyCycle0;
                }
            }
            if ((checkpoint.ResolvedQueueMask & 2) != 0 &&
                _prefetchTimingToken1 == checkpointRequest.QueueToken1)
            {
                _prefetchCompletedCycle1 = checkpoint.QueueReadyCycle1;
            }

            if (checkpoint.ResolvedCpuNextBusCycle is { } nextBusCycle)
            {
                // Replay supplies the same next-transfer result as a scalar
                // access. Neither the executor horizon nor the ready phase
                // identifies this cursor without that bus timing contract.
                _cpuBusCycle = checkpoint.RebaseCpuTimeline
                    ? nextBusCycle
                    : Math.Max(_cpuBusCycle, nextBusCycle);
            }
            if (checkpoint.RebaseCpuTimeline)
            {
                _cpuBusReadyCycle = checkpoint.LastReadyCycle;
                _cpuRetireBusCycle = checkpoint.ArchitecturalRetireCycle;
            }
            else
            {
                _cpuBusReadyCycle = Math.Max(
                    _cpuBusReadyCycle,
                    checkpoint.LastReadyCycle);
                _cpuRetireBusCycle = Math.Max(
                    _cpuRetireBusCycle,
                    checkpoint.ArchitecturalRetireCycle);
            }
            if (_hasPendingPrefetch &&
                checkpoint.HasTrimmedPendingTransition &&
                checkpoint.TrimmedPendingOriginalCycle ==
                    _pendingPrefetchVirtualRequestedCycle)
            {
                _pendingPrefetchEarliestCycle = checkpoint.RebaseCpuTimeline
                    ? checkpoint.ResolvedPendingRequestCycle
                    : Math.Max(
                        _pendingPrefetchEarliestCycle,
                        checkpoint.ResolvedPendingRequestCycle);
                _pendingPrefetchBlocksInstructionEntry |=
                    checkpoint.PendingSuccessorBlocksInstructionEntry;
            }
            if (!checkpoint.RebaseCpuTimeline)
            {
                RebasePendingPrefetchAfterDeferredSynchronization();
            }
        }

        private void TrimDeferredPrefetchQueueSuffix(
            in M68kDeferredCpuTrimmedInstructionFetch trimmedFetch)
        {
            var firstTrimmedToken = trimmedFetch.FirstToken;
            while (_prefetchCount > 0)
            {
                var tailToken = _prefetchCount == 2
                    ? _prefetchTimingToken1
                    : _prefetchTimingToken0;
                if (tailToken < firstTrimmedToken)
                {
                    break;
                }

                if (_prefetchCount == 2)
                {
                    _prefetchTimingToken1 = 0;
                    _prefetchDeferredCpuBusBatchEligible1 = false;
                    _prefetchCount = 1;
                }
                else
                {
                    _prefetchTimingToken0 = 0;
                    _prefetchDeferredCpuBusBatchEligible0 = false;
                    _prefetchCount = 0;
                }
            }

            var startDelay = _m68000BusCycleTiming?.M68000BusCycleStartDelay ?? 0;
            var pendingAddress = unchecked(
                _prefetchAddress + (uint)(_prefetchCount * 2));
            var earliestCycle = State.Cycles + startDelay;
            _hasPendingPrefetch = true;
            _pendingPrefetchAddress = pendingAddress;
            _pendingPrefetchEarliestCycle = earliestCycle;
            _pendingPrefetchPublicationPhase = trimmedFetch.PublicationPhase;
            _pendingPrefetchRetirementFloor = trimmedFetch.RetirementFloor;
            _pendingPrefetchPublicationContext = trimmedFetch.PublicationContext;
            _pendingPrefetchVirtualRequestedCycle = trimmedFetch.VirtualRequestedCycle;
            _pendingPrefetchBlocksInstructionEntry = false;
            _pendingPrefetchAddressPhaseIssued = false;
            _pendingPrefetchEarliestCycle = Math.Max(
                _pendingPrefetchEarliestCycle,
                trimmedFetch.VirtualRequestedCycle);
            _cpuBusCycle = earliestCycle;
        }

        private void RebasePendingPrefetchAfterDeferredSynchronization()
        {
            if (!_hasPendingPrefetch)
            {
                return;
            }

            var startDelay = _m68000BusCycleTiming?.M68000BusCycleStartDelay ?? 0;
            var earliestCycle = State.Cycles + startDelay;
            _pendingPrefetchEarliestCycle = Math.Max(
                _pendingPrefetchEarliestCycle,
                Math.Max(earliestCycle, _cpuBusCycle));
            _pendingPrefetchVirtualRequestedCycle = Math.Max(
                _pendingPrefetchVirtualRequestedCycle,
                Math.Max(earliestCycle, _cpuBusCycle));
            _cpuBusCycle = Math.Max(_cpuBusCycle, _pendingPrefetchEarliestCycle);
            if (_prefetchCount == 0)
            {
                // Keep the empty queue's frozen diagnostic/transition state in
                // the same shape as scalar retirement.
                _prefetchCompletedCycle0 = State.Cycles;
                _prefetchCompletedCycle1 = State.Cycles;
            }
        }





        private bool TryExecuteCachedFixedPlanGraph(
            int maxInstructions,
            long? targetCycle,
            IM68kInstructionBoundary boundary,
            out int executedInstructions)
        {
            executedInstructions = 0;
            if ((State.StatusRegister & M68kCpuState.Trace) != 0 ||
                maxInstructions <= 1 ||
                !targetCycle.HasValue ||
                _hasPendingPrefetch ||
                _prefetchCount == 0 ||
                _prefetchAddress != State.ProgramCounter ||
                _fixedPlanRunBus == null ||
                !_fixedPlanRunBus.TryGetFixedPlanRunWindow(
                    State.ProgramCounter,
                    out var runWindow) ||
                !runWindow.ContainsWord(State.ProgramCounter) ||
                !runWindow.ContainsWord(unchecked(State.ProgramCounter + 2)))
            {
                return false;
            }

            var entryWord1 = _prefetchCount > 1
                ? _prefetchWord1
                : runWindow.ReadWord(unchecked(State.ProgramCounter + 2));
            var allowFastMemory = _fastMemoryBus != null;
            var slotIndex = GetFixedPlanRunCacheSlot(
                State.ProgramCounter,
                _prefetchWord0,
                entryWord1);
            if (!FixedPlanRunSlotMatches(
                    slotIndex,
                    State.ProgramCounter,
                    _prefetchWord0,
                    entryWord1,
                    in runWindow,
                    allowFastMemory) &&
                !BuildFixedPlanRun(
                    slotIndex,
                    State.ProgramCounter,
                    _prefetchWord0,
                    entryWord1,
                    in runWindow,
                    allowFastMemory))
            {
                return false;
            }

            var slot = _fixedPlanRunSlots![slotIndex];
            var pureBoundary = boundary as IM68kPureCpuTraceBatchBoundary;
            var memoryBoundary = boundary as IM68kBusAccessTraceBatchBoundary;
            var previousCycle = State.Cycles;
            long batchTargetCycle;
            if (slot.ContainsFastMemory)
            {
                if (memoryBoundary == null ||
                    !memoryBoundary.TryBeginBusAccessTraceBatch(
                        State,
                        targetCycle.Value,
                        out batchTargetCycle))
                {
                    return false;
                }
            }
            else if (pureBoundary == null ||
                !pureBoundary.TryBeginPureCpuTraceBatch(
                    State,
                    targetCycle.Value,
                    out batchTargetCycle))
            {
                return false;
            }

            var instructionBase = slotIndex * FixedPlanRunMaximumInstructions;
            var instructionIndex = FindFixedPlanRunInstructionIndex(
                instructionBase,
                slot.InstructionCount,
                State.ProgramCounter);
            var context = CaptureFixedBatchContext();
            var registers = CaptureFixedPlanRunRegisters();
            context.DirectRunFetch = true;
            context.DirectRunWindow = runWindow;
            var validateWindow = true;
            var loopStartContext = default(M68000FixedBatchContext);
            var loopStartCaptured = false;
            try
            {
                if (!slot.SinglePathLoop)
                {
                    ExecuteCachedFixedPlanGraphWalk(
                        ref context,
                        ref registers,
                        in runWindow,
                        slotIndex,
                        instructionBase,
                        slot.InstructionCount,
                        maxInstructions,
                        batchTargetCycle,
                        ref instructionIndex,
                        ref executedInstructions);
                    instructionIndex = FixedPlanRunExitIndex;
                }

                while (executedInstructions < maxInstructions &&
                    context.Cycles < batchTargetCycle &&
                    instructionIndex != FixedPlanRunExitIndex &&
                    instructionIndex < slot.InstructionCount)
                {
                    ref var instruction = ref _fixedPlanRunInstructions![
                        instructionBase + instructionIndex];
                    if ((validateWindow &&
                            !FixedPlanRunInstructionMatchesWindow(
                                in runWindow,
                                in instruction)) ||
                        context.ProgramCounter != instruction.ProgramCounter ||
                        context.PrefetchCount == 0 ||
                        context.PrefetchAddress != context.ProgramCounter ||
                        context.PrefetchWord0 != instruction.Opcode)
                    {
                        _fixedPlanRunSlots[slotIndex].Valid = false;
                        break;
                    }

                    if (!loopStartCaptured &&
                        instructionIndex == slot.SinglePathLoopStartIndex)
                    {
                        loopStartContext = context;
                        loopStartCaptured = true;
                    }

                    if (!TryExecuteCachedFixedPlanGraphInstruction(
                        ref context,
                        ref registers,
                        in instruction,
                        out var nextInstructionIndex,
                        out validateWindow))
                    {
                        break;
                    }

                    executedInstructions++;
                    if (loopStartCaptured &&
                        nextInstructionIndex == slot.SinglePathLoopStartIndex &&
                        !_plannedInterpreterCountersEnabled &&
                        FixedPlanRunLoopMatchesWindow(
                            in context.DirectRunWindow,
                            in slot,
                            instructionBase))
                    {
                        AdvanceCachedFixedPlanRunLoop(
                            ref context,
                            ref registers,
                            in slot,
                            instructionBase,
                            maxInstructions,
                            batchTargetCycle,
                            in loopStartContext,
                            ref executedInstructions);
                        loopStartCaptured = false;
                    }

                    instructionIndex = nextInstructionIndex;
                }
            }
            finally
            {
                CommitFixedPlanRunRegisters(in registers);
                CommitFixedBatchContext(in context);
            }

            if (executedInstructions == 0)
            {
                return false;
            }

            if (slot.ContainsFastMemory)
            {
                memoryBoundary!.AfterBusAccessTraceBatch(
                    previousCycle,
                    State.Cycles,
                    executedInstructions);
            }
            else
            {
                pureBoundary!.AfterPureCpuTraceBatch(
                    previousCycle,
                    State.Cycles,
                    executedInstructions);
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void ExecuteCachedFixedPlanGraphWalk(
            ref M68000FixedBatchContext context,
            ref M68000FixedPlanRunRegisters registers,
            in M68kFixedPlanRunWindow runWindow,
            int slotIndex,
            int instructionBase,
            byte instructionCount,
            int maxInstructions,
            long batchTargetCycle,
            ref byte instructionIndex,
            ref int executedInstructions)
        {
            var validateWindow = true;
            while (executedInstructions < maxInstructions &&
                context.Cycles < batchTargetCycle &&
                instructionIndex != FixedPlanRunExitIndex &&
                instructionIndex < instructionCount)
            {
                ref var instruction = ref _fixedPlanRunInstructions![
                    instructionBase + instructionIndex];
                if ((validateWindow &&
                        !FixedPlanRunInstructionMatchesWindow(
                            in runWindow,
                            in instruction)) ||
                    context.ProgramCounter != instruction.ProgramCounter ||
                    context.PrefetchCount == 0 ||
                    context.PrefetchAddress != context.ProgramCounter ||
                    context.PrefetchWord0 != instruction.Opcode)
                {
                    _fixedPlanRunSlots![slotIndex].Valid = false;
                    break;
                }

                if (!TryExecuteCachedFixedPlanGraphInstruction(
                    ref context,
                    ref registers,
                    in instruction,
                    out instructionIndex,
                    out validateWindow))
                {
                    break;
                }

                executedInstructions++;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool FixedPlanRunInstructionMatchesWindow(
            in M68kFixedPlanRunWindow runWindow,
            in M68000FixedPlanRunInstruction instruction)
        {
            if (!runWindow.ContainsWord(instruction.ProgramCounter) ||
                runWindow.ReadWord(instruction.ProgramCounter) != instruction.Opcode)
            {
                return false;
            }

            if (instruction.WordLength > 1)
            {
                var address = unchecked(instruction.ProgramCounter + 2);
                if (!runWindow.ContainsWord(address) ||
                    runWindow.ReadWord(address) != instruction.ExtensionWord0)
                {
                    return false;
                }
            }

            if (instruction.WordLength > 2)
            {
                var address = unchecked(instruction.ProgramCounter + 4);
                if (!runWindow.ContainsWord(address) ||
                    runWindow.ReadWord(address) != instruction.ExtensionWord1)
                {
                    return false;
                }
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool FixedPlanRunLoopMatchesWindow(
            in M68kFixedPlanRunWindow runWindow,
            in M68000FixedPlanRunSlot slot,
            int instructionBase)
        {
            var instructionIndex = (int)slot.SinglePathLoopStartIndex;
            var checkedInstructions = 0;
            while (checkedInstructions++ < slot.InstructionCount)
            {
                ref var instruction = ref _fixedPlanRunInstructions![
                    instructionBase + instructionIndex];
                if (!FixedPlanRunInstructionMatchesWindow(in runWindow, in instruction))
                {
                    return false;
                }

                instructionIndex = instruction.TakenIndex != FixedPlanRunExitIndex
                    ? instruction.TakenIndex
                    : instruction.FallthroughIndex;
                if (instructionIndex == slot.SinglePathLoopStartIndex)
                {
                    return true;
                }

                if (instructionIndex == FixedPlanRunExitIndex)
                {
                    return false;
                }
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsFixedPlanRunEntryOpcode(ushort opcode, bool allowFastMemory)
        {
            var kind = M68kOpcodePlanTable.Kinds[opcode];
            return IsFixedPlanBatchOpcode(opcode, kind) ||
                IsShortConditionalBranch(opcode, kind) ||
                (allowFastMemory && IsFastMemoryRunKind(opcode, kind));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsShortConditionalBranch(ushort opcode, M68kOpcodePlanKind kind)
            => kind == M68kOpcodePlanKind.Branch &&
                (opcode & 0x00FF) != 0 &&
                ((opcode >> 8) & 0x0F) is >= 2 and <= 15;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsFastMemoryRunKind(ushort opcode, M68kOpcodePlanKind kind)
            => IsFastMemoryDataKind(opcode, kind) ||
                (kind == M68kOpcodePlanKind.Dbcc && (opcode & 0xFFF8) == 0x51C8);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryGetFixedPlanRunWordLength(
            ushort opcode,
            M68kOpcodePlanKind kind,
            bool allowFastMemory,
            out byte wordLength)
        {
            if (IsFixedPlanBatchOpcode(opcode, kind))
            {
                wordLength = 1;
                return true;
            }

            if (IsShortConditionalBranch(opcode, kind))
            {
                wordLength = 1;
                return true;
            }

            if (allowFastMemory && IsFastMemoryRunKind(opcode, kind))
            {
                wordLength = kind switch
                {
                    M68kOpcodePlanKind.MoveLongDataToAbsoluteLong => 3,
                    M68kOpcodePlanKind.Dbcc => 2,
                    _ => 1
                };
                return true;
            }

            wordLength = 0;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int GetFixedPlanRunCacheSlot(
            uint programCounter,
            ushort word0,
            ushort word1)
            => (int)(((programCounter >> 1) ^ word0 ^ ((uint)word1 << 7)) &
                (FixedPlanRunCacheSlotCount - 1));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool FixedPlanRunSlotMatches(
            int slotIndex,
            uint programCounter,
            ushort word0,
            ushort word1,
            in M68kFixedPlanRunWindow runWindow,
            bool allowFastMemory)
        {
            ref var slot = ref _fixedPlanRunSlots![slotIndex];
            var fetchWindow = runWindow.FetchWindow;
            return slot.Valid &&
                (!slot.ContainsFastMemory || allowFastMemory) &&
                slot.EntryProgramCounter == programCounter &&
                slot.EntryWord0 == word0 &&
                slot.EntryWord1 == word1 &&
                slot.WindowStartAddress == fetchWindow.StartAddress &&
                slot.WindowEndAddressExclusive == fetchWindow.EndAddressExclusive &&
                ReferenceEquals(slot.WindowMemory, fetchWindow.Memory) &&
                slot.WindowMemoryOffset == fetchWindow.MemoryOffset &&
                slot.WindowBusTag == fetchWindow.BusTag &&
                ReferenceEquals(slot.GenerationSource, fetchWindow.GenerationSource) &&
                slot.Generation == fetchWindow.Generation &&
                fetchWindow.GenerationSource.Length != 0 &&
                fetchWindow.GenerationSource[0] == fetchWindow.Generation;
        }

        private bool BuildFixedPlanRun(
            int slotIndex,
            uint entryProgramCounter,
            ushort entryWord0,
            ushort entryWord1,
            in M68kFixedPlanRunWindow runWindow,
            bool allowFastMemory)
        {
            ref var slot = ref _fixedPlanRunSlots![slotIndex];
            slot.Valid = false;
            var instructionBase = slotIndex * FixedPlanRunMaximumInstructions;
            var instructionCount = 0;
            Span<uint> pendingProgramCounters = stackalloc uint[FixedPlanRunMaximumInstructions];
            Span<uint> fallthroughProgramCounters = stackalloc uint[FixedPlanRunMaximumInstructions];
            Span<uint> takenProgramCounters = stackalloc uint[FixedPlanRunMaximumInstructions];
            Span<bool> hasFallthrough = stackalloc bool[FixedPlanRunMaximumInstructions];
            Span<bool> hasTaken = stackalloc bool[FixedPlanRunMaximumInstructions];
            var pendingCount = 1;
            pendingProgramCounters[0] = entryProgramCounter;
            var containsFastMemory = false;
            var hasConditionalFlow = false;

            while (pendingCount != 0 && instructionCount < FixedPlanRunMaximumInstructions)
            {
                var programCounter = pendingProgramCounters[--pendingCount];
                if (FindFixedPlanRunInstructionIndex(
                    instructionBase,
                    instructionCount,
                    programCounter) != FixedPlanRunExitIndex)
                {
                    continue;
                }

                if (!TryDecodeFixedPlanRunInstruction(
                    entryProgramCounter,
                    entryWord0,
                    entryWord1,
                    programCounter,
                    in runWindow,
                    allowFastMemory,
                    out var instruction,
                    out var fallthroughProgramCounter,
                    out var instructionHasFallthrough,
                    out var takenProgramCounter,
                    out var instructionHasTaken))
                {
                    continue;
                }

                var currentIndex = instructionCount++;
                _fixedPlanRunInstructions![instructionBase + currentIndex] = instruction;
                fallthroughProgramCounters[currentIndex] = fallthroughProgramCounter;
                takenProgramCounters[currentIndex] = takenProgramCounter;
                hasFallthrough[currentIndex] = instructionHasFallthrough;
                hasTaken[currentIndex] = instructionHasTaken;
                containsFastMemory |= IsFastMemoryDataKind(instruction.Opcode, instruction.Kind);
                hasConditionalFlow |= instruction.Kind is
                    M68kOpcodePlanKind.Branch or M68kOpcodePlanKind.Dbcc;

                QueueFixedPlanRunSuccessor(
                    fallthroughProgramCounter,
                    instructionHasFallthrough,
                    in runWindow,
                    allowFastMemory,
                    pendingProgramCounters,
                    ref pendingCount);
                QueueFixedPlanRunSuccessor(
                    takenProgramCounter,
                    instructionHasTaken,
                    in runWindow,
                    allowFastMemory,
                    pendingProgramCounters,
                    ref pendingCount);
            }

            for (var index = 0; index < instructionCount; index++)
            {
                ref var instruction = ref _fixedPlanRunInstructions![instructionBase + index];
                instruction.FallthroughIndex = hasFallthrough[index]
                    ? FindFixedPlanRunInstructionIndex(
                        instructionBase,
                        instructionCount,
                        fallthroughProgramCounters[index])
                    : FixedPlanRunExitIndex;
                instruction.TakenIndex = hasTaken[index]
                    ? FindFixedPlanRunInstructionIndex(
                        instructionBase,
                        instructionCount,
                        takenProgramCounters[index])
                    : FixedPlanRunExitIndex;
            }

            if (instructionCount == 0 ||
                !FixedPlanRunGraphHasCycle(instructionBase, instructionCount))
            {
                return false;
            }

            var singlePathLoopStartIndex = FixedPlanRunExitIndex;
            var singlePathLoop = !containsFastMemory &&
                !hasConditionalFlow &&
                TryGetSinglePathLoopStart(
                    instructionBase,
                    instructionCount,
                    out singlePathLoopStartIndex);

            var fetchWindow = runWindow.FetchWindow;
            slot.EntryProgramCounter = entryProgramCounter;
            slot.ContainsFastMemory = containsFastMemory;
            slot.HasConditionalFlow = hasConditionalFlow;
            slot.SinglePathLoop = singlePathLoop;
            slot.EntryWord0 = entryWord0;
            slot.EntryWord1 = entryWord1;
            slot.WindowStartAddress = fetchWindow.StartAddress;
            slot.WindowEndAddressExclusive = fetchWindow.EndAddressExclusive;
            slot.WindowMemory = fetchWindow.Memory;
            slot.WindowMemoryOffset = fetchWindow.MemoryOffset;
            slot.WindowBusTag = fetchWindow.BusTag;
            slot.GenerationSource = fetchWindow.GenerationSource;
            slot.Generation = fetchWindow.Generation;
            slot.InstructionCount = (byte)instructionCount;
            slot.SinglePathLoopStartIndex = singlePathLoopStartIndex;
            slot.Valid = true;
            return true;
        }

        private bool TryDecodeFixedPlanRunInstruction(
            uint entryProgramCounter,
            ushort entryWord0,
            ushort entryWord1,
            uint programCounter,
            in M68kFixedPlanRunWindow runWindow,
            bool allowFastMemory,
            out M68000FixedPlanRunInstruction instruction,
            out uint fallthroughProgramCounter,
            out bool hasFallthrough,
            out uint takenProgramCounter,
            out bool hasTaken)
        {
            instruction = default;
            fallthroughProgramCounter = 0;
            hasFallthrough = false;
            takenProgramCounter = 0;
            hasTaken = false;
            if ((programCounter & 1) != 0 || !runWindow.ContainsWord(programCounter))
            {
                return false;
            }

            var opcode = programCounter == entryProgramCounter
                ? entryWord0
                : runWindow.ReadWord(programCounter);
            if (programCounter == unchecked(entryProgramCounter + 2) &&
                entryWord1 != runWindow.ReadWord(programCounter))
            {
                return false;
            }

            var kind = M68kOpcodePlanTable.Kinds[opcode];
            if (!TryGetFixedPlanRunWordLength(
                opcode,
                kind,
                allowFastMemory,
                out var wordLength))
            {
                return false;
            }

            ushort extensionWord0 = 0;
            ushort extensionWord1 = 0;
            if (wordLength > 1)
            {
                var extensionAddress = unchecked(programCounter + 2);
                if (!runWindow.ContainsWord(extensionAddress))
                {
                    return false;
                }

                extensionWord0 = programCounter == entryProgramCounter &&
                    entryWord1 == runWindow.ReadWord(extensionAddress)
                        ? entryWord1
                        : runWindow.ReadWord(extensionAddress);
            }

            if (wordLength > 2)
            {
                var extensionAddress = unchecked(programCounter + 4);
                if (!runWindow.ContainsWord(extensionAddress))
                {
                    return false;
                }

                extensionWord1 = runWindow.ReadWord(extensionAddress);
            }

            var sequentialProgramCounter = unchecked(
                programCounter + ((uint)wordLength * 2u));
            if (kind == M68kOpcodePlanKind.ShortUnconditionalBranch)
            {
                takenProgramCounter = unchecked(
                    programCounter + 2u + (uint)(int)(sbyte)opcode);
                hasTaken = IsFixedPlanRunSuccessorFetchCovered(
                    in runWindow,
                    takenProgramCounter);
                if (!hasTaken)
                {
                    return false;
                }
            }
            else if (IsShortConditionalBranch(opcode, kind))
            {
                fallthroughProgramCounter = sequentialProgramCounter;
                takenProgramCounter = unchecked(
                    programCounter + 2u + (uint)(int)(sbyte)opcode);
                hasFallthrough = IsFixedPlanRunSuccessorFetchCovered(
                    in runWindow,
                    fallthroughProgramCounter);
                hasTaken = IsFixedPlanRunSuccessorFetchCovered(
                    in runWindow,
                    takenProgramCounter);
                if (!hasFallthrough || !hasTaken)
                {
                    return false;
                }
            }
            else if (kind == M68kOpcodePlanKind.Dbcc)
            {
                fallthroughProgramCounter = sequentialProgramCounter;
                takenProgramCounter = unchecked(
                    programCounter + 2u + (uint)(int)(short)extensionWord0);
                hasFallthrough = IsFixedPlanRunSuccessorFetchCovered(
                    in runWindow,
                    fallthroughProgramCounter);
                hasTaken = IsFixedPlanRunSuccessorFetchCovered(
                    in runWindow,
                    takenProgramCounter);
                if (!hasFallthrough || !hasTaken)
                {
                    return false;
                }
            }
            else
            {
                fallthroughProgramCounter = sequentialProgramCounter;
                hasFallthrough = IsFixedPlanRunSuccessorFetchCovered(
                    in runWindow,
                    fallthroughProgramCounter);
            }

            instruction.ProgramCounter = programCounter;
            instruction.Opcode = opcode;
            instruction.ExtensionWord0 = extensionWord0;
            instruction.ExtensionWord1 = extensionWord1;
            instruction.WordLength = wordLength;
            instruction.Kind = kind;
            instruction.PackedPlan = M68kOpcodePlanTable.PackedPlans[opcode];
            instruction.FallthroughIndex = FixedPlanRunExitIndex;
            instruction.TakenIndex = FixedPlanRunExitIndex;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsFastMemoryDataKind(ushort opcode, M68kOpcodePlanKind kind)
            => kind is
                M68kOpcodePlanKind.MoveLongPostincrementToData or
                M68kOpcodePlanKind.MoveLongDataToAbsoluteLong ||
                (kind == M68kOpcodePlanKind.Move && (opcode & 0xF1F8) == 0x2010); // MOVE.L (An),Dn

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsFixedPlanRunSuccessorFetchCovered(
            in M68kFixedPlanRunWindow runWindow,
            uint programCounter)
            => (programCounter & 1) == 0 &&
                runWindow.ContainsWord(programCounter) &&
                runWindow.ContainsWord(unchecked(programCounter + 2));

        private static void QueueFixedPlanRunSuccessor(
            uint programCounter,
            bool hasSuccessor,
            in M68kFixedPlanRunWindow runWindow,
            bool allowFastMemory,
            Span<uint> pendingProgramCounters,
            ref int pendingCount)
        {
            if (!hasSuccessor || pendingCount >= pendingProgramCounters.Length)
            {
                return;
            }

            var opcode = runWindow.ReadWord(programCounter);
            if (!IsFixedPlanRunEntryOpcode(opcode, allowFastMemory))
            {
                return;
            }

            for (var index = 0; index < pendingCount; index++)
            {
                if (pendingProgramCounters[index] == programCounter)
                {
                    return;
                }
            }

            pendingProgramCounters[pendingCount++] = programCounter;
        }

        private byte FindFixedPlanRunInstructionIndex(
            int instructionBase,
            int instructionCount,
            uint programCounter)
        {
            for (var index = 0; index < instructionCount; index++)
            {
                if (_fixedPlanRunInstructions![instructionBase + index].ProgramCounter ==
                    programCounter)
                {
                    return (byte)index;
                }
            }

            return FixedPlanRunExitIndex;
        }

        private bool FixedPlanRunGraphHasCycle(int instructionBase, int instructionCount)
        {
            for (var index = 0; index < instructionCount; index++)
            {
                ref var instruction = ref _fixedPlanRunInstructions![instructionBase + index];
                if ((instruction.FallthroughIndex != FixedPlanRunExitIndex &&
                        FixedPlanRunHasPath(
                            instructionBase,
                            instructionCount,
                            instruction.FallthroughIndex,
                            (byte)index)) ||
                    (instruction.TakenIndex != FixedPlanRunExitIndex &&
                        FixedPlanRunHasPath(
                            instructionBase,
                            instructionCount,
                            instruction.TakenIndex,
                            (byte)index)))
                {
                    return true;
                }
            }

            return false;
        }

        private bool FixedPlanRunHasPath(
            int instructionBase,
            int instructionCount,
            byte startIndex,
            byte targetIndex)
        {
            Span<byte> pending = stackalloc byte[FixedPlanRunMaximumInstructions];
            Span<bool> visited = stackalloc bool[FixedPlanRunMaximumInstructions];
            var pendingCount = 1;
            pending[0] = startIndex;
            while (pendingCount != 0)
            {
                var index = pending[--pendingCount];
                if (index == targetIndex)
                {
                    return true;
                }

                if (index >= instructionCount || visited[index])
                {
                    continue;
                }

                visited[index] = true;
                ref var instruction = ref _fixedPlanRunInstructions![instructionBase + index];
                if (instruction.FallthroughIndex != FixedPlanRunExitIndex &&
                    pendingCount < pending.Length)
                {
                    pending[pendingCount++] = instruction.FallthroughIndex;
                }

                if (instruction.TakenIndex != FixedPlanRunExitIndex &&
                    pendingCount < pending.Length)
                {
                    pending[pendingCount++] = instruction.TakenIndex;
                }
            }

            return false;
        }

        private bool TryGetSinglePathLoopStart(
            int instructionBase,
            int instructionCount,
            out byte loopStartIndex)
        {
            Span<bool> visited = stackalloc bool[FixedPlanRunMaximumInstructions];
            var index = (byte)0;
            for (var count = 0; count <= instructionCount; count++)
            {
                if (index == FixedPlanRunExitIndex || index >= instructionCount)
                {
                    break;
                }

                if (visited[index])
                {
                    loopStartIndex = index;
                    return true;
                }

                visited[index] = true;
                ref var instruction = ref _fixedPlanRunInstructions![instructionBase + index];
                var fallthrough = instruction.FallthroughIndex;
                var taken = instruction.TakenIndex;
                if (fallthrough != FixedPlanRunExitIndex && taken != FixedPlanRunExitIndex)
                {
                    break;
                }

                index = taken != FixedPlanRunExitIndex ? taken : fallthrough;
            }

            loopStartIndex = FixedPlanRunExitIndex;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private M68000FixedPlanRunRegisters CaptureFixedPlanRunRegisters()
            => new()
            {
                D0 = State.D[0],
                D1 = State.D[1],
                D2 = State.D[2],
                D3 = State.D[3],
                D4 = State.D[4],
                D5 = State.D[5],
                D6 = State.D[6],
                D7 = State.D[7],
                A0 = State.A[0],
                A1 = State.A[1],
                A2 = State.A[2],
                A3 = State.A[3],
                A4 = State.A[4],
                A5 = State.A[5],
                A6 = State.A[6],
                A7 = State.A[7],
                StatusRegister = State.StatusRegister
            };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CommitFixedPlanRunRegisters(in M68000FixedPlanRunRegisters registers)
        {
            State.D[0] = registers.D0;
            State.D[1] = registers.D1;
            State.D[2] = registers.D2;
            State.D[3] = registers.D3;
            State.D[4] = registers.D4;
            State.D[5] = registers.D5;
            State.D[6] = registers.D6;
            State.D[7] = registers.D7;
            State.A[0] = registers.A0;
            State.A[1] = registers.A1;
            State.A[2] = registers.A2;
            State.A[3] = registers.A3;
            State.A[4] = registers.A4;
            State.A[5] = registers.A5;
            State.A[6] = registers.A6;
            State.StatusRegister = registers.StatusRegister;
            // A7 must go through SetActiveStackPointer so the saved supervisor or
            // user stack pointer tracks it, exactly as SetAddressRegister does on
            // the scalar path. ADDQ/SUBQ with an address-register destination is
            // an admitted kind, so a run can legitimately move A7; assigning
            // State.A[7] directly leaves the saved copy stale and the next
            // supervisor/user transition then restores that stale value.
            // The status register is committed first so the active stack mode is
            // settled before the pointer is stored, which keeps this correct even
            // if a future kind is admitted that can change the supervisor bit.
            State.SetActiveStackPointer(registers.A7);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint GetFixedPlanRunAddressRegister(
            in M68000FixedPlanRunRegisters registers,
            int register)
            => register switch
            {
                0 => registers.A0,
                1 => registers.A1,
                2 => registers.A2,
                3 => registers.A3,
                4 => registers.A4,
                5 => registers.A5,
                6 => registers.A6,
                _ => registers.A7
            };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetFixedPlanRunAddressRegister(
            ref M68000FixedPlanRunRegisters registers,
            int register,
            uint value)
        {
            switch (register)
            {
                case 0: registers.A0 = value; break;
                case 1: registers.A1 = value; break;
                case 2: registers.A2 = value; break;
                case 3: registers.A3 = value; break;
                case 4: registers.A4 = value; break;
                case 5: registers.A5 = value; break;
                case 6: registers.A6 = value; break;
                default: registers.A7 = value; break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryExecuteCachedFixedPlanGraphInstruction(
            ref M68000FixedBatchContext context,
            ref M68000FixedPlanRunRegisters registers,
            in M68000FixedPlanRunInstruction instruction,
            out byte nextInstructionIndex,
            out bool validateWindow)
        {
            validateWindow = true;
            if (instruction.Kind == M68kOpcodePlanKind.Branch)
            {
                return TryExecuteCachedFixedPlanConditionalBranch(
                    ref context,
                    ref registers,
                    in instruction,
                    out nextInstructionIndex);
            }

            if (instruction.Kind == M68kOpcodePlanKind.Dbcc)
            {
                return TryExecuteCachedFixedPlanDbra(
                    ref context,
                    ref registers,
                    in instruction,
                    out nextInstructionIndex);
            }

            if (IsFastMemoryDataKind(instruction.Opcode, instruction.Kind))
            {
                var executed = TryExecuteCachedFastMemoryRunInstruction(
                    ref context,
                    ref registers,
                    in instruction,
                    out validateWindow);
                nextInstructionIndex = instruction.FallthroughIndex;
                return executed;
            }

            ExecuteCachedFixedPlanRunInstruction(
                ref context,
                ref registers,
                in instruction);
            nextInstructionIndex = instruction.TakenIndex != FixedPlanRunExitIndex
                ? instruction.TakenIndex
                : instruction.FallthroughIndex;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryExecuteCachedFixedPlanConditionalBranch(
            ref M68000FixedBatchContext context,
            ref M68000FixedPlanRunRegisters registers,
            in M68000FixedPlanRunInstruction instruction,
            out byte nextInstructionIndex)
        {
            var plan = instruction.PackedPlan;
            var taken = M68kIntegerSemantics.EvaluateCondition(
                registers.StatusRegister,
                plan.Condition);
            nextInstructionIndex = taken
                ? instruction.TakenIndex
                : instruction.FallthroughIndex;
            if (nextInstructionIndex == FixedPlanRunExitIndex)
            {
                return false;
            }

            BeginFixedBatchInstruction(ref context);
            BeginCachedRunInstruction(ref context, in instruction);
            if (taken)
            {
                ExecuteFixedBatchShortBranch(
                    ref context,
                    plan.Displacement,
                    retainStartedConditionalFallthrough: true);
                RecordPlannedFast(instruction.Kind);
                CompleteFixedBatchInstruction(
                    ref context,
                    PlannedRetireMode.PrefetchHandled);
                return true;
            }

            context.PendingInternalCycles += 4;
            CommitStartedFixedBatchConditionalBranchFallthroughPrefetch(
                ref context);
            CommitShortConditionalBranchFallthroughPrefetch(ref context);
            SetFixedBatchInstructionCycles(ref context, 8);
            RecordPlannedFast(instruction.Kind);
            CompleteFixedBatchInstruction(ref context, PlannedRetireMode.General);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryExecuteCachedFixedPlanDbra(
            ref M68000FixedBatchContext context,
            ref M68000FixedPlanRunRegisters registers,
            in M68000FixedPlanRunInstruction instruction,
            out byte nextInstructionIndex)
        {
            var target = unchecked(
                instruction.ProgramCounter + 2u +
                (uint)(int)(short)instruction.ExtensionWord0);
            if ((target & 1) != 0)
            {
                nextInstructionIndex = FixedPlanRunExitIndex;
                return false;
            }

            var register = instruction.PackedPlan.Register;
            var oldData = GetFixedPlanRunDataRegister(in registers, register);
            var oldCounter = (ushort)oldData;
            var counter = unchecked((ushort)(oldCounter - 1));
            var taken = counter != 0xFFFF;
            nextInstructionIndex = taken
                ? instruction.TakenIndex
                : instruction.FallthroughIndex;
            if (nextInstructionIndex == FixedPlanRunExitIndex)
            {
                return false;
            }

            BeginFixedBatchInstruction(ref context);
            BeginCachedRunInstruction(ref context, in instruction);
            context.PendingInternalCycles += 2;
            var displacement = FetchFixedBatchWordWithoutTopUp(ref context);
            System.Diagnostics.Debug.Assert(displacement == instruction.ExtensionWord0);
            SetFixedPlanRunDataRegister(
                ref registers,
                register,
                (oldData & 0xFFFF_0000u) | counter);
            if (taken)
            {
                SetFixedBatchInstructionCycles(ref context, 10);
                context.ProgramCounter = target;
                FlushFixedBatchPrefetch(ref context);
                context.PrefetchAddress = target;
                var opcodeReadyCycle = TopUpFixedBatchPrefetchOne(ref context);
                context.InstructionInterruptSample = new M68000InterruptSample(
                    opcodeReadyCycle, context.ReadyBusTimingToken);
                RegisterDeferredInterruptSamples(in context);
                var extensionReadyCycle = TopUpFixedBatchPrefetchOne(ref context);
                context.RetireBusCycle = Math.Max(
                    context.RetireBusCycle,
                    extensionReadyCycle);
                context.ExceptionEntryNotBeforeCycle = Math.Max(
                    context.ExceptionEntryNotBeforeCycle,
                    extensionReadyCycle);
            }
            else
            {
                _ = ReadFixedBatchPrefetchWord(
                    ref context,
                    target,
                    out _,
                    out _);
                var fallthrough = context.ProgramCounter;
                FlushFixedBatchPrefetch(ref context);
                context.PrefetchAddress = fallthrough;
                _ = TopUpFixedBatchPrefetchOne(ref context);
                var readyCycle = TopUpFixedBatchPrefetchOne(ref context);
                context.InstructionInterruptSample = new M68000InterruptSample(
                    readyCycle, context.ReadyBusTimingToken);
                RegisterDeferredInterruptSamples(in context);
                context.RetireBusCycle = Math.Max(context.RetireBusCycle, readyCycle);
                context.ExceptionEntryNotBeforeCycle = Math.Max(
                    context.ExceptionEntryNotBeforeCycle,
                    readyCycle);
                SetFixedBatchInstructionCycles(ref context, 14);
            }

            context.SkipRetirePrefetchTopUp = true;
            RecordPlannedFast(instruction.Kind);
            CompleteFixedBatchInstruction(ref context, PlannedRetireMode.General);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteCachedFixedPlanRunInstruction(
            ref M68000FixedBatchContext context,
            ref M68000FixedPlanRunRegisters registers,
            in M68000FixedPlanRunInstruction instruction)
        {
            BeginFixedBatchInstruction(ref context);
            var instructionPc = context.ProgramCounter;
            context.ActiveInstructionProgramCounter = instructionPc;
            var consumedFromFullPlannedQueue = context.PrefetchCount == 2;
            var opcode = ConsumeFixedBatchPrefetchedWord(ref context);
            System.Diagnostics.Debug.Assert(opcode == instruction.Opcode);
            context.LastOpcode = opcode;
            context.LastInstructionProgramCounter = instructionPc;

            var plan = instruction.PackedPlan;
            var retireMode = PlannedRetireMode.SequentialOneWordRefill;
            var instructionCycles = 0;
            switch (instruction.Kind)
            {
                case M68kOpcodePlanKind.Nop:
                    instructionCycles = 4;
                    break;
                case M68kOpcodePlanKind.Moveq:
                    var moveq = unchecked((uint)(int)plan.Displacement);
                    SetFixedPlanRunDataRegister(ref registers, plan.Register, moveq);
                    SetFixedPlanRunLogicFlags(
                        ref registers.StatusRegister,
                        moveq,
                        M68kOperandSize.Long);
                    instructionCycles = 4;
                    break;
                case M68kOpcodePlanKind.ShortUnconditionalBranch:
                    ExecuteFixedBatchShortBranch(ref context, plan.Displacement);
                    retireMode = PlannedRetireMode.PrefetchHandled;
                    break;
                case M68kOpcodePlanKind.QuickRegister:
                    instructionCycles = ExecuteFixedPlanRunQuickRegister(
                        ref registers,
                        in plan);
                    break;
                case M68kOpcodePlanKind.QuickLongDataRegister:
                    ExecuteFixedPlanRunQuickLongDataRegister(ref registers, in plan);
                    instructionCycles = 8;
                    break;
                case M68kOpcodePlanKind.DataRegisterLongOrToRegister:
                case M68kOpcodePlanKind.DataRegisterLongEorToDestination:
                case M68kOpcodePlanKind.DataRegisterLongAndToRegister:
                    ExecuteFixedPlanRunLongLogical(ref registers, in plan);
                    instructionCycles = 8;
                    break;
                case M68kOpcodePlanKind.DataRegisterLongAddToRegister:
                    ExecuteFixedPlanRunAddLong(ref registers, in plan);
                    instructionCycles = 8;
                    break;
                case M68kOpcodePlanKind.DataRegisterUnary:
                    instructionCycles = ExecuteFixedPlanRunDataRegisterUnary(ref registers, in plan);
                    break;
                case M68kOpcodePlanKind.RegisterShift:
                    instructionCycles = ExecuteFixedPlanRunRegisterShift(ref registers, opcode);
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unsupported cached fixed-plan operation {instruction.Kind}.");
            }

            if (instructionCycles != 0)
            {
                SetFixedBatchInstructionCycles(ref context, instructionCycles);
            }

            RecordPlannedFast(instruction.Kind);
            if (retireMode == PlannedRetireMode.SequentialOneWordRefill &&
                !consumedFromFullPlannedQueue)
            {
                retireMode = PlannedRetireMode.General;
            }

            CompleteFixedBatchInstruction(ref context, retireMode);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryExecuteCachedFastMemoryRunInstruction(
            ref M68000FixedBatchContext context,
            ref M68000FixedPlanRunRegisters registers,
            in M68000FixedPlanRunInstruction instruction,
            out bool validateWindow)
        {
            validateWindow = false;
            var plan = instruction.PackedPlan;
            if (instruction.Kind is M68kOpcodePlanKind.Move or M68kOpcodePlanKind.MoveLongPostincrementToData)
            {
                var sourceAddress = GetFixedPlanRunAddressRegister(
                    in registers,
                    plan.SourceRegister);
                if ((sourceAddress & 1) != 0)
                {
                    return false;
                }

                var busAddress = GetCpuBusAddress(sourceAddress);
                if (!_fastMemoryBus!.TryReadFastLong(
                    busAddress,
                    M68kBusAccessKind.CpuDataRead,
                    out var value))
                {
                    return false;
                }

                BeginFixedBatchInstruction(ref context);
                BeginCachedRunInstruction(ref context, in instruction);
                var requestedCycle = BeginFixedBatchDataAccess(ref context);
                if (_m68000BusCycleTiming is not null)
                {
                    // The fast RAM load has no side effects. Keep both word
                    // timings so the fixed run samples IPL at the first phase.
                    CompleteFixedBatchDataAccess(
                        ref context, busAddress, M68kOperandSize.Word, M68kBusAccessKind.CpuDataRead,
                        isWrite: false, requestedCycle);
                    context.InstructionInterruptSample = new M68000InterruptSample(
                        context.ReadyBusCycle, Immediate: true);
                    CompleteFixedBatchDataAccess(
                        ref context, GetCpuBusAddress(unchecked(sourceAddress + 2)), M68kOperandSize.Word,
                        M68kBusAccessKind.CpuDataRead, isWrite: false, BeginFixedBatchDataAccess(ref context));
                }
                else
                {
                    CompleteFixedBatchDataAccess(
                        ref context, busAddress, M68kOperandSize.Long, M68kBusAccessKind.CpuDataRead,
                        isWrite: false, requestedCycle);
                }

                if (instruction.Kind == M68kOpcodePlanKind.MoveLongPostincrementToData)
                {
                    SetFixedPlanRunAddressRegister(
                        ref registers,
                        plan.SourceRegister,
                        unchecked(sourceAddress + 4));
                }
                SetFixedPlanRunDataRegister(
                    ref registers,
                    plan.DestinationRegister,
                    value);
                SetFixedPlanRunLogicFlags(
                    ref registers.StatusRegister,
                    value,
                    M68kOperandSize.Long);
                SetFixedBatchInstructionCycles(ref context, 12);
                RecordPlannedFast(instruction.Kind);
                CompleteFixedBatchInstruction(
                    ref context,
                    PlannedRetireMode.SequentialOneWordRefill);
                return true;
            }

            if (instruction.Kind == M68kOpcodePlanKind.MoveLongDataToAbsoluteLong)
            {
                var destinationAddress =
                    ((uint)instruction.ExtensionWord0 << 16) |
                    instruction.ExtensionWord1;
                if ((destinationAddress & 1) != 0)
                {
                    return false;
                }

                var instructionEntryContext = context;
                BeginFixedBatchInstruction(ref context);
                BeginCachedRunInstruction(ref context, in instruction);
                var high = FetchFixedBatchWordWithoutTopUp(ref context);
                var low = FetchFixedBatchWordWithoutTopUp(ref context);
                System.Diagnostics.Debug.Assert(high == instruction.ExtensionWord0);
                System.Diagnostics.Debug.Assert(low == instruction.ExtensionWord1);
                var value = GetFixedPlanRunDataRegister(in registers, plan.SourceRegister);
                TopUpFixedBatchPrefetchOne(ref context);
                if (!TryWriteFixedBatchFastLong(
                    ref context,
                    destinationAddress,
                    value))
                {
                    context = instructionEntryContext;
                    return false;
                }

                SetFixedPlanRunLogicFlags(
                    ref registers.StatusRegister,
                    value,
                    M68kOperandSize.Long);

                var fetchWindow = context.DirectRunWindow.FetchWindow;
                var normalizedDestination = destinationAddress & fetchWindow.AddressMask;
                validateWindow = normalizedDestination < fetchWindow.EndAddressExclusive &&
                    (ulong)normalizedDestination + 4u > fetchWindow.StartAddress;

                var readyCycle = TopUpFixedBatchPrefetchOne(ref context);
                context.RetireBusCycle = Math.Max(context.RetireBusCycle, readyCycle);
                context.SkipRetirePrefetchTopUp = true;
                SetFixedBatchInstructionCycles(ref context, 20);
                RecordPlannedFast(instruction.Kind);
                CompleteFixedBatchInstruction(ref context, PlannedRetireMode.General);
                return true;
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void BeginCachedRunInstruction(
            ref M68000FixedBatchContext context,
            in M68000FixedPlanRunInstruction instruction)
        {
            var instructionPc = context.ProgramCounter;
            context.ActiveInstructionProgramCounter = instructionPc;
            var opcode = ConsumeFixedBatchPrefetchedWord(ref context);
            System.Diagnostics.Debug.Assert(opcode == instruction.Opcode);
            context.LastOpcode = opcode;
            context.LastInstructionProgramCounter = instructionPc;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort FetchFixedBatchWordWithoutTopUp(
            ref M68000FixedBatchContext context)
        {
            if (context.PrefetchCount == 0 ||
                context.PrefetchAddress != context.ProgramCounter)
            {
                FlushFixedBatchPrefetch(ref context);
                context.PrefetchAddress = context.ProgramCounter;
                TopUpFixedBatchPrefetchOne(ref context);
            }

            return ConsumeFixedBatchPrefetchedWord(ref context);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryReadFixedBatchFastLong(
            ref M68000FixedBatchContext context,
            uint address,
            out uint value)
        {
            var busAddress = GetCpuBusAddress(address);
            var requestedCycle = BeginFixedBatchDataAccess(ref context);
            if (!_fastMemoryBus!.TryReadFastLong(
                busAddress,
                M68kBusAccessKind.CpuDataRead,
                out value))
            {
                return false;
            }

            CompleteFixedBatchDataAccess(
                ref context,
                busAddress,
                M68kOperandSize.Long,
                M68kBusAccessKind.CpuDataRead,
                isWrite: false,
                requestedCycle);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryWriteFixedBatchFastLong(
            ref M68000FixedBatchContext context,
            uint address,
            uint value)
        {
            var busAddress = GetCpuBusAddress(address);
            var requestedCycle = BeginFixedBatchDataAccess(ref context);
            if (!_fastMemoryBus!.TryWriteFastLong(
                busAddress,
                value,
                M68kBusAccessKind.CpuDataWrite))
            {
                return false;
            }

            if (_m68000BusCycleTiming is not null)
            {
                CompleteFixedBatchDataAccess(
                    ref context, busAddress, M68kOperandSize.Word, M68kBusAccessKind.CpuDataWrite,
                    isWrite: true, requestedCycle);
                CompleteFixedBatchDataAccess(
                    ref context, GetCpuBusAddress(unchecked(address + 2)), M68kOperandSize.Word,
                    M68kBusAccessKind.CpuDataWrite, isWrite: true, BeginFixedBatchDataAccess(ref context));
                context.InstructionInterruptSample = new M68000InterruptSample(
                    context.ReadyBusCycle, IncludeSetupBoundary: true);
            }
            else
            {
                CompleteFixedBatchDataAccess(
                    ref context, busAddress, M68kOperandSize.Long, M68kBusAccessKind.CpuDataWrite,
                    isWrite: true, requestedCycle);
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long BeginFixedBatchDataAccess(ref M68000FixedBatchContext context)
        {
            var cycle = context.Cycles;
            if (context.PendingInternalCycles != 0)
            {
                cycle += context.PendingInternalCycles;
                context.PendingInternalCycles = 0;
            }

            if (_m68000BusCycleTiming != null)
            {
                cycle += _m68000BusCycleTiming.M68000BusCycleStartDelay;
            }

            return Math.Max(cycle, context.NextBusCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CompleteFixedBatchDataAccess(
            ref M68000FixedBatchContext context,
            uint address,
            M68kOperandSize size,
            M68kBusAccessKind accessKind,
            bool isWrite,
            long requestedCycle)
        {
            var timing = GetM68000BusAccessTiming(
                address,
                size,
                accessKind,
                isWrite,
                requestedCycle,
                requestedCycle);
            context.NextBusCycle = timing.NextBusCycle;
            context.ReadyBusCycle = timing.ReadyCycle;
            context.RetireBusCycle = Math.Max(
                context.RetireBusCycle,
                timing.ReadyCycle);
            context.Cycles = timing.ReadyCycle;
        }

        private void AdvanceCachedFixedPlanRunLoop(
            ref M68000FixedBatchContext context,
            ref M68000FixedPlanRunRegisters registers,
            in M68000FixedPlanRunSlot slot,
            int instructionBase,
            int maxInstructions,
            long batchTargetCycle,
            in M68000FixedBatchContext loopStartContext,
            ref int executedInstructions)
        {
            var loopLength = GetSinglePathLoopLength(in slot, instructionBase);
            var loopCycles = context.Cycles - loopStartContext.Cycles;
            if (loopLength <= 0 ||
                loopCycles <= 0 ||
                !IsSteadyFixedPlanRunLoop(in loopStartContext, in context, loopCycles))
            {
                return;
            }

            var repeatCount = (maxInstructions - executedInstructions) / loopLength;
            if (repeatCount <= 0)
            {
                return;
            }

            var cyclesUntilTarget = batchTargetCycle - context.Cycles;
            if (cyclesUntilTarget <= 0)
            {
                return;
            }

            repeatCount = (int)Math.Min(
                repeatCount,
                cyclesUntilTarget / loopCycles);
            if (repeatCount <= 0)
            {
                return;
            }

            for (var repeat = 0; repeat < repeatCount; repeat++)
            {
                var operationIndex = (int)slot.SinglePathLoopStartIndex;
                do
                {
                    ref var operation = ref _fixedPlanRunInstructions![
                        instructionBase + operationIndex];
                    ExecuteFixedPlanRunArchitecturalOperation(
                        ref registers,
                        in operation);
                    operationIndex = operation.TakenIndex != FixedPlanRunExitIndex
                        ? operation.TakenIndex
                        : operation.FallthroughIndex;
                }
                while (operationIndex != slot.SinglePathLoopStartIndex &&
                    operationIndex != FixedPlanRunExitIndex);
            }

            var advancedCycles = loopCycles * repeatCount;
            context.Cycles += advancedCycles;
            context.InstructionStart += advancedCycles;
            context.InstructionFloor += advancedCycles;
            context.NextBusCycle += advancedCycles;
            context.ReadyBusCycle += advancedCycles;
            context.RetireBusCycle += advancedCycles;
            if (context.ExceptionEntryNotBeforeCycle != 0)
            {
                context.ExceptionEntryNotBeforeCycle += advancedCycles;
            }
            context.PrefetchReadyCycle0 += advancedCycles;
            context.PrefetchReadyCycle1 += advancedCycles;
            if (context.HasPendingPrefetch)
            {
                context.PendingPrefetchEarliestCycle += advancedCycles;
            }

            context.InstructionEntryBusCycle += advancedCycles;
            context.InstructionEntryReadyCycle0 += advancedCycles;
            context.InstructionEntryReadyCycle1 += advancedCycles;
            if (context.InstructionInterruptSampleCycle != long.MinValue)
            {
                context.InstructionInterruptSample = context.InstructionInterruptSample with
                {
                    Cycle = context.InstructionInterruptSampleCycle + advancedCycles,
                    DeferredFetchToken = 0
                };
            }

            if (context.LastInterruptSampleCycle != long.MinValue)
            {
                context.LastInterruptSample = context.LastInterruptSample with
                {
                    Cycle = context.LastInterruptSampleCycle + advancedCycles,
                    DeferredFetchToken = 0
                };
            }

            RegisterDeferredInterruptSamples(in context);
            executedInstructions += repeatCount * loopLength;
        }

        private int GetSinglePathLoopLength(
            in M68000FixedPlanRunSlot slot,
            int instructionBase)
        {
            var length = 0;
            var instructionIndex = slot.SinglePathLoopStartIndex;
            do
            {
                if (instructionIndex == FixedPlanRunExitIndex ||
                    instructionIndex >= slot.InstructionCount ||
                    length >= slot.InstructionCount)
                {
                    return 0;
                }

                ref var instruction = ref _fixedPlanRunInstructions![
                    instructionBase + instructionIndex];
                instructionIndex = instruction.TakenIndex != FixedPlanRunExitIndex
                    ? instruction.TakenIndex
                    : instruction.FallthroughIndex;
                length++;
            }
            while (instructionIndex != slot.SinglePathLoopStartIndex);

            return length;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsSteadyFixedPlanRunLoop(
            in M68000FixedBatchContext before,
            in M68000FixedBatchContext after,
            long cycleDelta)
            => after.ProgramCounter == before.ProgramCounter &&
                after.PrefetchAddress == before.PrefetchAddress &&
                after.PrefetchWord0 == before.PrefetchWord0 &&
                after.PrefetchWord1 == before.PrefetchWord1 &&
                after.PrefetchCount == before.PrefetchCount &&
                after.HasPendingPrefetch == before.HasPendingPrefetch &&
                after.PendingPrefetchAddress == before.PendingPrefetchAddress &&
                after.PendingPrefetchAddressPhaseIssued ==
                    before.PendingPrefetchAddressPhaseIssued &&
                after.ConsumeWithoutPrefetch == before.ConsumeWithoutPrefetch &&
                after.SkipRetirePrefetchTopUp == before.SkipRetirePrefetchTopUp &&
                after.PrefetchReadyCycle0 - before.PrefetchReadyCycle0 == cycleDelta &&
                after.PrefetchReadyCycle1 - before.PrefetchReadyCycle1 == cycleDelta &&
                after.NextBusCycle - before.NextBusCycle == cycleDelta &&
                after.ReadyBusCycle - before.ReadyBusCycle == cycleDelta &&
                after.RetireBusCycle - before.RetireBusCycle == cycleDelta;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteFixedPlanRunArchitecturalOperation(
            ref M68000FixedPlanRunRegisters registers,
            in M68000FixedPlanRunInstruction instruction)
        {
            var plan = instruction.PackedPlan;
            switch (instruction.Kind)
            {
                case M68kOpcodePlanKind.Nop:
                case M68kOpcodePlanKind.ShortUnconditionalBranch:
                    return;
                case M68kOpcodePlanKind.Moveq:
                    var moveq = unchecked((uint)(int)plan.Displacement);
                    SetFixedPlanRunDataRegister(ref registers, plan.Register, moveq);
                    SetFixedPlanRunLogicFlags(
                        ref registers.StatusRegister,
                        moveq,
                        M68kOperandSize.Long);
                    return;
                case M68kOpcodePlanKind.QuickRegister:
                    _ = ExecuteFixedPlanRunQuickRegister(ref registers, in plan);
                    return;
                case M68kOpcodePlanKind.QuickLongDataRegister:
                    ExecuteFixedPlanRunQuickLongDataRegister(ref registers, in plan);
                    return;
                case M68kOpcodePlanKind.DataRegisterLongOrToRegister:
                case M68kOpcodePlanKind.DataRegisterLongEorToDestination:
                case M68kOpcodePlanKind.DataRegisterLongAndToRegister:
                    ExecuteFixedPlanRunLongLogical(ref registers, in plan);
                    return;
                case M68kOpcodePlanKind.DataRegisterLongAddToRegister:
                    ExecuteFixedPlanRunAddLong(ref registers, in plan);
                    return;
                case M68kOpcodePlanKind.DataRegisterUnary:
                    _ = ExecuteFixedPlanRunDataRegisterUnary(ref registers, in plan);
                    return;
                case M68kOpcodePlanKind.RegisterShift:
                    _ = ExecuteFixedPlanRunRegisterShift(ref registers, instruction.Opcode);
                    return;
                default:
                    // Control-flow kinds have no architectural effect to replay
                    // here. Anything else admitted to the fixed-plan batch must
                    // be listed above: silently skipping it would let the loop
                    // fast-forward charge an instruction's cycles while dropping
                    // its register and flag effect.
                    if (IsFixedPlanBatchKind(instruction.Kind))
                    {
                        throw new InvalidOperationException(
                            $"Fixed-plan-run loop replay is missing an architectural " +
                            $"operation for {instruction.Kind}.");
                    }

                    return;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int ExecuteFixedPlanRunQuickRegister(
            ref M68000FixedPlanRunRegisters registers,
            in M68kPackedOpcodePlan plan)
        {
            var count = (uint)plan.QuickValue;
            var register = plan.DestinationRegister;
            var subtract = plan.Variant != 0;
            if (plan.DestinationMode == 1)
            {
                var oldAddress = GetFixedPlanRunAddressRegister(in registers, register);
                SetFixedPlanRunAddressRegister(
                    ref registers,
                    register,
                    subtract
                        ? unchecked(oldAddress - count)
                        : unchecked(oldAddress + count));
                return 8;
            }

            var size = plan.Size;
            var mask = M68kCpuState.Mask(size);
            var oldRegister = GetFixedPlanRunDataRegister(in registers, register);
            var arithmetic = subtract
                ? M68kIntegerSemantics.Subtract(oldRegister & mask, count, size)
                : M68kIntegerSemantics.Add(oldRegister & mask, count, size);
            SetFixedPlanRunDataRegister(
                ref registers,
                register,
                size == M68kOperandSize.Long
                    ? arithmetic.Value
                    : (oldRegister & ~mask) | arithmetic.Value);
            SetFixedPlanRunArithmeticFlags(
                ref registers.StatusRegister,
                arithmetic.Value,
                size,
                arithmetic.Overflow,
                arithmetic.Carry);
            return size == M68kOperandSize.Long ? 8 : 4;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ExecuteFixedPlanRunQuickLongDataRegister(
            ref M68000FixedPlanRunRegisters registers,
            in M68kPackedOpcodePlan plan)
        {
            var old = GetFixedPlanRunDataRegister(in registers, plan.DestinationRegister);
            var arithmetic = plan.Variant != 0
                ? M68kIntegerSemantics.Subtract(old, plan.QuickValue, M68kOperandSize.Long)
                : M68kIntegerSemantics.Add(old, plan.QuickValue, M68kOperandSize.Long);
            SetFixedPlanRunDataRegister(
                ref registers,
                plan.DestinationRegister,
                arithmetic.Value);
            SetFixedPlanRunArithmeticFlags(
                ref registers.StatusRegister,
                arithmetic.Value,
                M68kOperandSize.Long,
                arithmetic.Overflow,
                arithmetic.Carry);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ExecuteFixedPlanRunLongLogical(
            ref M68000FixedPlanRunRegisters registers,
            in M68kPackedOpcodePlan plan)
        {
            var source = GetFixedPlanRunDataRegister(in registers, plan.SourceRegister);
            var destination = GetFixedPlanRunDataRegister(in registers, plan.Register);
            int resultRegister;
            uint result;
            if (plan.Kind == M68kOpcodePlanKind.DataRegisterLongEorToDestination)
            {
                resultRegister = plan.SourceRegister;
                result = source ^ destination;
            }
            else
            {
                resultRegister = plan.Register;
                result = plan.Kind == M68kOpcodePlanKind.DataRegisterLongOrToRegister
                    ? source | destination
                    : source & destination;
            }

            SetFixedPlanRunDataRegister(ref registers, resultRegister, result);
            SetFixedPlanRunLogicFlags(
                ref registers.StatusRegister,
                result,
                M68kOperandSize.Long);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ExecuteFixedPlanRunAddLong(
            ref M68000FixedPlanRunRegisters registers,
            in M68kPackedOpcodePlan plan)
        {
            var arithmetic = M68kIntegerSemantics.Add(
                GetFixedPlanRunDataRegister(in registers, plan.Register),
                GetFixedPlanRunDataRegister(in registers, plan.SourceRegister),
                M68kOperandSize.Long);
            SetFixedPlanRunDataRegister(ref registers, plan.Register, arithmetic.Value);
            SetFixedPlanRunArithmeticFlags(
                ref registers.StatusRegister,
                arithmetic.Value,
                M68kOperandSize.Long,
                arithmetic.Overflow,
                arithmetic.Carry);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetFixedPlanRunLogicFlags(
            ref ushort statusRegister,
            uint value,
            M68kOperandSize size)
            => statusRegister = (ushort)(
                (statusRegister & ~M68kIntegerSemantics.LogicFlags) |
                M68kIntegerSemantics.GetNegativeZeroFlags(value, size));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetFixedPlanRunArithmeticFlags(
            ref ushort statusRegister,
            uint value,
            M68kOperandSize size,
            bool overflow,
            bool carry)
        {
            var flags = M68kIntegerSemantics.GetNegativeZeroFlags(value, size);
            if (overflow)
            {
                flags |= M68kCpuState.Overflow;
            }

            if (carry)
            {
                flags |= M68kCpuState.Carry | M68kCpuState.Extend;
            }

            statusRegister = (ushort)(
                (statusRegister & ~M68kIntegerSemantics.ArithmeticFlags) |
                flags);
        }

        /// <summary>
        /// The cached fixed-plan-run form of the NEGX/SUBX condition codes: the
        /// extend flag is an input borrow, zero is only ever <em>cleared</em>
        /// (never set), and carry drives both C and X. Mirrors
        /// <see cref="SubtractWithExtend"/> exactly.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetFixedPlanRunExtendArithmeticFlags(
            ref ushort statusRegister,
            uint value,
            M68kOperandSize size,
            bool overflow,
            bool carry)
        {
            var status = statusRegister;
            if (value != 0)
            {
                status &= unchecked((ushort)~M68kCpuState.Zero);
            }

            status &= unchecked((ushort)~(
                M68kCpuState.Negative |
                M68kCpuState.Overflow |
                M68kCpuState.Carry |
                M68kCpuState.Extend));
            if ((value & M68kCpuState.SignBit(size)) != 0)
            {
                status |= M68kCpuState.Negative;
            }

            if (overflow)
            {
                status |= M68kCpuState.Overflow;
            }

            if (carry)
            {
                status |= (ushort)(M68kCpuState.Carry | M68kCpuState.Extend);
            }

            statusRegister = status;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint GetFixedPlanRunDataRegister(
            in M68000FixedPlanRunRegisters registers,
            int register)
            => register switch
            {
                0 => registers.D0,
                1 => registers.D1,
                2 => registers.D2,
                3 => registers.D3,
                4 => registers.D4,
                5 => registers.D5,
                6 => registers.D6,
                _ => registers.D7
            };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetFixedPlanRunDataRegister(
            ref M68000FixedPlanRunRegisters registers,
            int register,
            uint value)
        {
            switch (register)
            {
                case 0: registers.D0 = value; break;
                case 1: registers.D1 = value; break;
                case 2: registers.D2 = value; break;
                case 3: registers.D3 = value; break;
                case 4: registers.D4 = value; break;
                case 5: registers.D5 = value; break;
                case 6: registers.D6 = value; break;
                default: registers.D7 = value; break;
            }
        }

        /// <summary>
        /// The cached fixed-plan-run form of <see cref="ExecuteDataRegisterUnaryOperation"/>,
        /// operating on the run's register snapshot instead of <see cref="State"/>.
        /// </summary>
        /// <returns>The retirement cycles for the instruction.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ExecuteFixedPlanRunDataRegisterUnary(
            ref M68000FixedPlanRunRegisters registers,
            in M68kPackedOpcodePlan plan)
        {
            var operation = plan.Variant << 8;
            var size = plan.Size;
            var register = plan.Register;
            var mask = M68kCpuState.Mask(size);
            var current = GetFixedPlanRunDataRegister(in registers, register) & mask;
            switch (operation)
            {
                case 0x4000:
                {
                    var borrowIn = (registers.StatusRegister & M68kCpuState.Extend) != 0 ? 1u : 0u;
                    var negatedWithExtend = M68kIntegerSemantics.Subtract(0, current, size, borrowIn);
                    SetFixedPlanRunSizedDataRegister(
                        ref registers,
                        register,
                        negatedWithExtend.Value & mask,
                        size,
                        mask);
                    SetFixedPlanRunExtendArithmeticFlags(
                        ref registers.StatusRegister,
                        negatedWithExtend.Value,
                        size,
                        negatedWithExtend.Overflow,
                        negatedWithExtend.Carry);
                    break;
                }
                case 0x4200:
                    SetFixedPlanRunSizedDataRegister(ref registers, register, 0, size, mask);
                    SetFixedPlanRunLogicFlags(ref registers.StatusRegister, 0, size);
                    break;
                case 0x4400:
                {
                    var negated = M68kIntegerSemantics.Subtract(0, current, size);
                    SetFixedPlanRunSizedDataRegister(
                        ref registers,
                        register,
                        negated.Value & mask,
                        size,
                        mask);
                    SetFixedPlanRunArithmeticFlags(
                        ref registers.StatusRegister,
                        negated.Value,
                        size,
                        negated.Overflow,
                        negated.Carry);
                    break;
                }
                case 0x4600:
                {
                    var inverted = (~current) & mask;
                    SetFixedPlanRunSizedDataRegister(ref registers, register, inverted, size, mask);
                    SetFixedPlanRunLogicFlags(ref registers.StatusRegister, inverted, size);
                    break;
                }
                default:
                    SetFixedPlanRunLogicFlags(ref registers.StatusRegister, current, size);
                    break;
            }

            return GetDataRegisterUnaryCycles(operation, size);
        }

        /// <summary>
        /// Writes a sized result into a run-snapshot data register, preserving the
        /// bits above the operand size exactly as <see cref="WriteDataRegister"/> does.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetFixedPlanRunSizedDataRegister(
            ref M68000FixedPlanRunRegisters registers,
            int register,
            uint value,
            M68kOperandSize size,
            uint mask)
        {
            var merged = size == M68kOperandSize.Long
                ? value
                : (GetFixedPlanRunDataRegister(in registers, register) & ~mask) | (value & mask);
            SetFixedPlanRunDataRegister(ref registers, register, merged);
        }

        private bool TryExecuteFixedPlanBatch(
            int maxInstructions,
            long? targetCycle,
            IM68kBusAccessTraceBatchBoundary batchBoundary,
            out int executedInstructions,
            bool conservativeLoopOnly = false)
        {
            executedInstructions = 0;
            if ((State.StatusRegister & M68kCpuState.Trace) != 0 ||
                maxInstructions <= 1 ||
                !targetCycle.HasValue ||
                _instructionFrequency.Enabled)
            {
                return false;
            }

            if (!HasQueuedFixedPlanPair(conservativeLoopOnly))
            {
                return false;
            }

            var previousCycle = State.Cycles;
            if (!batchBoundary.TryBeginBusAccessTraceBatch(
                State,
                targetCycle.Value,
                out var batchTargetCycle))
            {
                return false;
            }

            executedInstructions = _opcodePlanDispatch switch
            {
                M68kOpcodePlanDispatch.KindTable => ExecuteFixedPlanKindBatch(
                    maxInstructions,
                    batchTargetCycle,
                    conservativeLoopOnly),
                M68kOpcodePlanDispatch.PackedPlan => ExecuteFixedPackedPlanBatch(
                    maxInstructions,
                    batchTargetCycle,
                    conservativeLoopOnly),
                _ => 0
            };

            if (executedInstructions == 0)
            {
                return false;
            }

            batchBoundary.AfterBusAccessTraceBatch(
                previousCycle,
                State.Cycles,
                executedInstructions);
            return true;
        }

        private int ExecuteFixedPlanKindBatch(
            int maxInstructions,
            long batchTargetCycle,
            bool conservativeLoopOnly)
        {
            var executedInstructions = 0;
            var context = CaptureFixedBatchContext();
            try
            {
                while (executedInstructions < maxInstructions &&
                    context.Cycles < batchTargetCycle &&
                    IsFixedBatchInstructionState(in context))
                {
                    var queuedOpcode = context.PrefetchWord0;
                    var kind = M68kOpcodePlanTable.Kinds[queuedOpcode];
                    if (!IsFixedPlanBatchOpcode(queuedOpcode, kind) ||
                        conservativeLoopOnly && !IsConservativeLoopBatchKind(kind))
                    {
                        break;
                    }

                    ExecuteFixedBatchKindInstruction(ref context, queuedOpcode, kind);
                    executedInstructions++;
                }
            }
            finally
            {
                CommitFixedBatchContext(in context);
            }

            return executedInstructions;
        }

        private int ExecuteFixedPackedPlanBatch(
            int maxInstructions,
            long batchTargetCycle,
            bool conservativeLoopOnly)
        {
            var executedInstructions = 0;
            var context = CaptureFixedBatchContext();
            try
            {
                while (executedInstructions < maxInstructions &&
                    context.Cycles < batchTargetCycle &&
                    IsFixedBatchInstructionState(in context))
                {
                    var queuedOpcode = context.PrefetchWord0;
                    var plan = M68kOpcodePlanTable.PackedPlans[queuedOpcode];
                    if (!IsFixedPlanBatchOpcode(queuedOpcode, plan.Kind) ||
                        conservativeLoopOnly && !IsConservativeLoopBatchKind(plan.Kind))
                    {
                        break;
                    }

                    ExecuteFixedBatchPackedInstruction(ref context, queuedOpcode, in plan);
                    executedInstructions++;
                }
            }
            finally
            {
                CommitFixedBatchContext(in context);
            }

            return executedInstructions;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteFixedBatchKindInstruction(
            ref M68000FixedBatchContext context,
            ushort queuedOpcode,
            M68kOpcodePlanKind kind)
        {
            BeginFixedBatchInstruction(ref context);
            var instructionPc = context.ProgramCounter;
            context.ActiveInstructionProgramCounter = instructionPc;
            var consumedFromFullPlannedQueue =
                context.PrefetchCount == 2 &&
                context.PrefetchAddress == instructionPc;
            var opcode = ConsumeFixedBatchPrefetchedWord(ref context);
            System.Diagnostics.Debug.Assert(opcode == queuedOpcode);
            context.LastOpcode = opcode;
            context.LastInstructionProgramCounter = instructionPc;

            var retireMode = ExecuteFixedBatchKindOperation(
                ref context,
                opcode,
                instructionPc,
                kind);
            System.Diagnostics.Debug.Assert(retireMode != PlannedRetireMode.Unsupported);
            if (retireMode == PlannedRetireMode.SequentialOneWordRefill &&
                !consumedFromFullPlannedQueue)
            {
                retireMode = PlannedRetireMode.General;
            }

            CompleteFixedBatchInstruction(ref context, retireMode);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteFixedBatchPackedInstruction(
            ref M68000FixedBatchContext context,
            ushort queuedOpcode,
            in M68kPackedOpcodePlan plan)
        {
            BeginFixedBatchInstruction(ref context);
            var instructionPc = context.ProgramCounter;
            context.ActiveInstructionProgramCounter = instructionPc;
            var consumedFromFullPlannedQueue =
                context.PrefetchCount == 2 &&
                context.PrefetchAddress == instructionPc;
            var opcode = ConsumeFixedBatchPrefetchedWord(ref context);
            System.Diagnostics.Debug.Assert(opcode == queuedOpcode);
            context.LastOpcode = opcode;
            context.LastInstructionProgramCounter = instructionPc;

            var retireMode = ExecuteFixedBatchPackedOperation(
                ref context,
                opcode,
                instructionPc,
                in plan);
            System.Diagnostics.Debug.Assert(retireMode != PlannedRetireMode.Unsupported);
            if (retireMode == PlannedRetireMode.SequentialOneWordRefill &&
                !consumedFromFullPlannedQueue)
            {
                retireMode = PlannedRetireMode.General;
            }

            CompleteFixedBatchInstruction(ref context, retireMode);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private M68000FixedBatchContext CaptureFixedBatchContext()
        {
            System.Diagnostics.Debug.Assert(!_deferredCpuBusBatchExecutionActive);
            System.Diagnostics.Debug.Assert(!_deferredCpuInstructionTimingStarted);
            return new M68000FixedBatchContext
            {
                Cycles = State.Cycles,
                ProgramCounter = State.ProgramCounter,
                LastOpcode = State.LastOpcode,
                LastInstructionProgramCounter = State.LastInstructionProgramCounter,
                InstructionCycleFloorActive = _instructionCycleFloorActive,
                InstructionStart = _instructionCycleStart,
                InstructionFloor = _instructionCycleFloor,
                PendingInternalCycles = _pendingInternalCycles,
                NextBusCycle = _cpuBusCycle,
                ReadyBusCycle = _cpuBusReadyCycle,
                ReadyBusTimingToken = _cpuBusReadyTimingToken,
                RetireBusCycle = _cpuRetireBusCycle,
                ExceptionEntryNotBeforeCycle = _exceptionEntryNotBeforeCycle,
                PrefetchAddress = _prefetchAddress,
                PrefetchWord0 = _prefetchWord0,
                PrefetchWord1 = _prefetchWord1,
                PrefetchReadyCycle0 = _prefetchCompletedCycle0,
                PrefetchReadyCycle1 = _prefetchCompletedCycle1,
                PrefetchTimingToken0 = _prefetchTimingToken0,
                PrefetchTimingToken1 = _prefetchTimingToken1,
                PrefetchDeferredBatchEligible0 = _prefetchDeferredCpuBusBatchEligible0,
                PrefetchDeferredBatchEligible1 = _prefetchDeferredCpuBusBatchEligible1,
                PrefetchCount = _prefetchCount,
                HasPendingPrefetch = _hasPendingPrefetch,
                PendingPrefetchAddress = _pendingPrefetchAddress,
                PendingPrefetchEarliestCycle = _pendingPrefetchEarliestCycle,
                PendingPrefetchBlocksInstructionEntry =
                    _pendingPrefetchBlocksInstructionEntry,
                PendingPrefetchAddressPhaseIssued =
                    _pendingPrefetchAddressPhaseIssued,
                ConsumeWithoutPrefetch = _consumeWithoutPrefetch,
                SkipRetirePrefetchTopUp = _skipRetirePrefetchTopUp,
                ActiveInstructionProgramCounter = _activeInstructionProgramCounter,
                InstructionEntryBusCycle = _instructionEntryBusCycle,
                InstructionEntryPrefetchCount = _instructionEntryPrefetchCount,
                InstructionEntryReadyCycle0 = _instructionEntryReadyCycle0,
                InstructionEntryReadyCycle1 = _instructionEntryReadyCycle1,
                InstructionInterruptSample = _instructionInterruptSample,
                LastInterruptSample = _lastInterruptSample,
                NextCpuDataAccessDelayCycles = _nextCpuDataAccessDelayCycles
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CommitFixedBatchContext(in M68000FixedBatchContext context)
        {
            State.Cycles = context.Cycles;
            State.ProgramCounter = context.ProgramCounter;
            State.LastOpcode = context.LastOpcode;
            State.LastInstructionProgramCounter = context.LastInstructionProgramCounter;
            _instructionCycleFloorActive = context.InstructionCycleFloorActive;
            _instructionCycleStart = context.InstructionStart;
            _instructionCycleFloor = context.InstructionFloor;
            _pendingInternalCycles = context.PendingInternalCycles;
            _cpuBusCycle = context.NextBusCycle;
            _cpuBusReadyCycle = context.ReadyBusCycle;
            _cpuBusReadyTimingToken = context.ReadyBusTimingToken;
            _cpuRetireBusCycle = context.RetireBusCycle;
            _exceptionEntryNotBeforeCycle = context.ExceptionEntryNotBeforeCycle;
            _prefetchAddress = context.PrefetchAddress;
            _prefetchWord0 = context.PrefetchWord0;
            _prefetchWord1 = context.PrefetchWord1;
            _prefetchCompletedCycle0 = context.PrefetchReadyCycle0;
            _prefetchCompletedCycle1 = context.PrefetchReadyCycle1;
            _prefetchTimingToken0 = context.PrefetchTimingToken0;
            _prefetchTimingToken1 = context.PrefetchTimingToken1;
            _prefetchDeferredCpuBusBatchEligible0 = context.PrefetchDeferredBatchEligible0;
            _prefetchDeferredCpuBusBatchEligible1 = context.PrefetchDeferredBatchEligible1;
            _prefetchCount = context.PrefetchCount;
            _hasPendingPrefetch = context.HasPendingPrefetch;
            _pendingPrefetchAddress = context.PendingPrefetchAddress;
            _pendingPrefetchEarliestCycle = context.PendingPrefetchEarliestCycle;
            _pendingPrefetchBlocksInstructionEntry =
                context.PendingPrefetchBlocksInstructionEntry;
            _pendingPrefetchAddressPhaseIssued =
                context.PendingPrefetchAddressPhaseIssued;
            _consumeWithoutPrefetch = context.ConsumeWithoutPrefetch;
            _skipRetirePrefetchTopUp = context.SkipRetirePrefetchTopUp;
            _activeInstructionProgramCounter = context.ActiveInstructionProgramCounter;
            _instructionEntryBusCycle = context.InstructionEntryBusCycle;
            _instructionEntryPrefetchCount = context.InstructionEntryPrefetchCount;
            _instructionEntryReadyCycle0 = context.InstructionEntryReadyCycle0;
            _instructionEntryReadyCycle1 = context.InstructionEntryReadyCycle1;
            _instructionInterruptSample = context.InstructionInterruptSample;
            _lastInterruptSample = context.LastInterruptSample;
            _nextCpuDataAccessDelayCycles = context.NextCpuDataAccessDelayCycles;
            RegisterDeferredInterruptSamples();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsFixedBatchInstructionState(in M68000FixedBatchContext context)
            => !State.Halted &&
                !State.Stopped &&
                (context.ProgramCounter & 1) == 0 &&
                context.PrefetchCount > 0 &&
                context.PrefetchAddress == context.ProgramCounter;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void BeginFixedBatchInstruction(ref M68000FixedBatchContext context)
        {
            context.ExceptionEntryNotBeforeCycle = 0;
            context.InstructionCycleFloorActive = true;
            context.InstructionStart = context.Cycles;
            context.InstructionEntryBusCycle = context.NextBusCycle;
            context.InstructionEntryPrefetchCount = context.PrefetchCount;
            context.InstructionEntryReadyCycle0 = context.PrefetchReadyCycle0;
            context.InstructionEntryReadyCycle1 = context.PrefetchReadyCycle1;
            context.InstructionInterruptSampleCycle = long.MinValue;
            RegisterDeferredInterruptSamples(in context);
            context.InstructionFloor = context.Cycles;
            context.NextBusCycle = Math.Max(context.NextBusCycle, context.Cycles);
            context.RetireBusCycle = Math.Max(context.RetireBusCycle, context.Cycles);
            context.PendingInternalCycles = 0;
            context.ConsumeWithoutPrefetch = false;
            context.NextCpuDataAccessDelayCycles = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort ConsumeFixedBatchPrefetchedWord(ref M68000FixedBatchContext context)
        {
            System.Diagnostics.Debug.Assert(context.PrefetchCount > 0);
            System.Diagnostics.Debug.Assert(context.PrefetchAddress == context.ProgramCounter);
            var value = context.PrefetchWord0;
            var completedCycle = context.PrefetchReadyCycle0;
            var address = context.PrefetchAddress;
            context.ProgramCounter = unchecked(address + 2);
            if (context.PendingInternalCycles != 0)
            {
                context.Cycles += context.PendingInternalCycles;
                context.PendingInternalCycles = 0;
            }

            if (context.Cycles < completedCycle)
            {
                context.Cycles = completedCycle;
            }

            if (context.RetireBusCycle < completedCycle)
            {
                context.RetireBusCycle = completedCycle;
            }

            context.PrefetchAddress = unchecked(address + 2);
            if (context.PrefetchCount > 1)
            {
                context.PrefetchWord0 = context.PrefetchWord1;
                context.PrefetchReadyCycle0 = context.PrefetchReadyCycle1;
                context.PrefetchTimingToken0 = context.PrefetchTimingToken1;
                context.PrefetchDeferredBatchEligible0 = context.PrefetchDeferredBatchEligible1;
                context.PrefetchCount = 1;
            }
            else
            {
                context.PrefetchCount = 0;
                context.PrefetchTimingToken0 = 0;
                context.PrefetchDeferredBatchEligible0 = false;
            }

            context.PrefetchTimingToken1 = 0;
            context.PrefetchDeferredBatchEligible1 = false;
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private PlannedRetireMode ExecuteFixedBatchKindOperation(
            ref M68000FixedBatchContext context,
            ushort opcode,
            uint instructionPc,
            M68kOpcodePlanKind kind)
        {
            switch (kind)
            {
                case M68kOpcodePlanKind.Nop:
                    SetFixedBatchInstructionCycles(ref context, 4);
                    break;
                case M68kOpcodePlanKind.Moveq:
                    ExecuteMoveqRegister((opcode >> 9) & 7, unchecked((sbyte)opcode));
                    SetFixedBatchInstructionCycles(ref context, 4);
                    break;
                case M68kOpcodePlanKind.ShortUnconditionalBranch:
                    ExecuteFixedBatchShortBranch(
                        ref context,
                        unchecked((sbyte)opcode));
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.PrefetchHandled;
                case M68kOpcodePlanKind.QuickRegister:
                    RecordPlannedFast(kind);
                    return CompleteFixedBatchRegisterQuickArithmetic(
                        ref context,
                        ExecuteQuickRegisterOperation(
                            (uint)((opcode >> 9) & 7),
                            DecodeQuickSize(opcode),
                            (opcode >> 3) & 7,
                            opcode & 7,
                            (opcode & 0x0100) != 0));
                case M68kOpcodePlanKind.QuickLongDataRegister:
                    var quickCount = (opcode >> 9) & 7;
                    ExecuteQuickLongDataRegisterOperation(
                        opcode & 7,
                        quickCount == 0 ? 8u : (uint)quickCount,
                        (opcode & 0x0100) != 0);
                    RecordPlannedFast(kind);
                    return CompleteFixedBatchRegisterQuickArithmetic(ref context, 8);
                case M68kOpcodePlanKind.DataRegisterLongOrToRegister:
                    ExecuteLongLogicalOperation(opcode, M68kOpcodePlanKind.DataRegisterLongOrToRegister);
                    SetFixedBatchInstructionCycles(ref context, 8);
                    break;
                case M68kOpcodePlanKind.DataRegisterLongEorToDestination:
                    ExecuteLongLogicalOperation(opcode, M68kOpcodePlanKind.DataRegisterLongEorToDestination);
                    SetFixedBatchInstructionCycles(ref context, 8);
                    break;
                case M68kOpcodePlanKind.DataRegisterLongAndToRegister:
                    ExecuteLongLogicalOperation(opcode, M68kOpcodePlanKind.DataRegisterLongAndToRegister);
                    SetFixedBatchInstructionCycles(ref context, 8);
                    break;
                case M68kOpcodePlanKind.DataRegisterLongAddToRegister:
                    ExecuteAddLongRegisterOperation((opcode >> 9) & 7, opcode & 7);
                    SetFixedBatchInstructionCycles(ref context, 8);
                    break;
                case M68kOpcodePlanKind.DataRegisterUnary:
                {
                    var unaryOperation = opcode & 0xFF00;
                    var unarySize = DecodeImmediateSize(opcode);
                    ExecuteDataRegisterUnaryOperationWithoutCycles(
                        unaryOperation,
                        opcode & 7,
                        unarySize);
                    SetFixedBatchInstructionCycles(
                        ref context,
                        GetDataRegisterUnaryCycles(unaryOperation, unarySize));
                    break;
                }
                case M68kOpcodePlanKind.RegisterShift:
                    SetFixedBatchInstructionCycles(
                        ref context,
                        ExecutePlannedRegisterShiftWithoutCycles(opcode));
                    break;
                default:
                    return PlannedRetireMode.Unsupported;
            }

            _ = instructionPc;
            RecordPlannedFast(kind);
            return PlannedRetireMode.SequentialOneWordRefill;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private PlannedRetireMode ExecuteFixedBatchPackedOperation(
            ref M68000FixedBatchContext context,
            ushort opcode,
            uint instructionPc,
            in M68kPackedOpcodePlan plan)
        {
            switch (plan.Kind)
            {
                case M68kOpcodePlanKind.Nop:
                    SetFixedBatchInstructionCycles(ref context, 4);
                    break;
                case M68kOpcodePlanKind.Moveq:
                    ExecuteMoveqRegister(plan.Register, plan.Displacement);
                    SetFixedBatchInstructionCycles(ref context, 4);
                    break;
                case M68kOpcodePlanKind.ShortUnconditionalBranch:
                    ExecuteFixedBatchShortBranch(ref context, plan.Displacement);
                    RecordPlannedFast(plan.Kind);
                    return PlannedRetireMode.PrefetchHandled;
                case M68kOpcodePlanKind.QuickRegister:
                    RecordPlannedFast(plan.Kind);
                    return CompleteFixedBatchRegisterQuickArithmetic(
                        ref context,
                        ExecuteQuickRegisterOperation(
                            plan.QuickValue,
                            plan.Size,
                            plan.DestinationMode,
                            plan.DestinationRegister,
                            plan.Variant != 0));
                case M68kOpcodePlanKind.QuickLongDataRegister:
                    ExecuteQuickLongDataRegisterOperation(
                        plan.DestinationRegister,
                        plan.QuickValue,
                        plan.Variant != 0);
                    RecordPlannedFast(plan.Kind);
                    return CompleteFixedBatchRegisterQuickArithmetic(ref context, 8);
                case M68kOpcodePlanKind.DataRegisterLongOrToRegister:
                    ExecutePackedLongLogicalOperation(in plan, plan.Kind);
                    SetFixedBatchInstructionCycles(ref context, 8);
                    break;
                case M68kOpcodePlanKind.DataRegisterLongEorToDestination:
                    ExecutePackedLongLogicalOperation(in plan, plan.Kind);
                    SetFixedBatchInstructionCycles(ref context, 8);
                    break;
                case M68kOpcodePlanKind.DataRegisterLongAndToRegister:
                    ExecutePackedLongLogicalOperation(in plan, plan.Kind);
                    SetFixedBatchInstructionCycles(ref context, 8);
                    break;
                case M68kOpcodePlanKind.DataRegisterLongAddToRegister:
                    ExecuteAddLongRegisterOperation(plan.Register, plan.SourceRegister);
                    SetFixedBatchInstructionCycles(ref context, 8);
                    break;
                case M68kOpcodePlanKind.DataRegisterUnary:
                {
                    var unaryOperation = plan.Variant << 8;
                    ExecuteDataRegisterUnaryOperationWithoutCycles(
                        unaryOperation,
                        plan.Register,
                        plan.Size);
                    SetFixedBatchInstructionCycles(
                        ref context,
                        GetDataRegisterUnaryCycles(unaryOperation, plan.Size));
                    break;
                }
                case M68kOpcodePlanKind.RegisterShift:
                    SetFixedBatchInstructionCycles(
                        ref context,
                        ExecutePlannedRegisterShiftWithoutCycles(opcode));
                    break;
                default:
                    return PlannedRetireMode.Unsupported;
            }

            _ = opcode;
            _ = instructionPc;
            RecordPlannedFast(plan.Kind);
            return PlannedRetireMode.SequentialOneWordRefill;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private PlannedRetireMode CompleteFixedBatchRegisterQuickArithmetic(
            ref M68000FixedBatchContext context,
            int cycles)
        {
            SetFixedBatchInstructionCycles(ref context, cycles);
            if (cycles != 8 || _m68000BusCycleTiming is null)
            {
                return PlannedRetireMode.SequentialOneWordRefill;
            }

            if (context.InstructionInterruptSampleCycle == long.MinValue)
            {
                context.InstructionInterruptSample = new M68000InterruptSample(
                    context.ReadyBusCycle,
                    context.ReadyBusTimingToken);
                RegisterDeferredInterruptSamples(in context);
            }

            var readyCycle = TopUpFixedBatchPrefetchOne(ref context);
            context.RetireBusCycle = Math.Max(context.RetireBusCycle, readyCycle);
            context.InstructionFloor = Math.Max(context.InstructionFloor, context.RetireBusCycle + 4);
            return PlannedRetireMode.PrefetchHandled;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteMoveqRegister(int register, int value)
        {
            State.D[register] = unchecked((uint)value);
            State.SetLongLogicFlags(State.D[register]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int ExecuteQuickRegisterOperation(
            uint count,
            M68kOperandSize size,
            int destinationMode,
            int register,
            bool subtract)
        {
            if (count == 0)
            {
                count = 8;
            }

            if (destinationMode == 1)
            {
                SetAddressRegister(
                    register,
                    subtract
                        ? unchecked(State.A[register] - count)
                        : unchecked(State.A[register] + count));
                return 8;
            }

            var old = State.D[register] & M68kCpuState.Mask(size);
            var result = subtract
                ? Subtract(old, count, size, setExtend: true)
                : Add(old, count, size, setExtend: true);
            WriteDataRegister(register, result, size);
            return size == M68kOperandSize.Long ? 8 : 4;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteQuickLongDataRegisterOperation(int register, uint count, bool subtract)
        {
            var old = State.D[register];
            var arithmetic = subtract
                ? M68kIntegerSemantics.Subtract(old, count, M68kOperandSize.Long)
                : M68kIntegerSemantics.Add(old, count, M68kOperandSize.Long);
            State.D[register] = arithmetic.Value;
            State.SetLongArithmeticFlags(arithmetic.Value, arithmetic.Overflow, arithmetic.Carry);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteLongLogicalOperation(ushort opcode, M68kOpcodePlanKind kind)
        {
            var register = (opcode >> 9) & 7;
            var sourceRegister = opcode & 7;
            if (kind == M68kOpcodePlanKind.DataRegisterLongEorToDestination)
            {
                var eor = State.D[sourceRegister] ^ State.D[register];
                State.D[sourceRegister] = eor;
                SetLogicFlags(eor, M68kOperandSize.Long);
                return;
            }

            var result = kind == M68kOpcodePlanKind.DataRegisterLongOrToRegister
                ? State.D[sourceRegister] | State.D[register]
                : State.D[sourceRegister] & State.D[register];
            State.D[register] = result;
            SetLogicFlags(result, M68kOperandSize.Long);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePackedLongLogicalOperation(
            in M68kPackedOpcodePlan plan,
            M68kOpcodePlanKind kind)
        {
            if (kind == M68kOpcodePlanKind.DataRegisterLongEorToDestination)
            {
                var eor = State.D[plan.SourceRegister] ^ State.D[plan.Register];
                State.D[plan.SourceRegister] = eor;
                SetLogicFlags(eor, M68kOperandSize.Long);
                return;
            }

            var result = kind == M68kOpcodePlanKind.DataRegisterLongOrToRegister
                ? State.D[plan.SourceRegister] | State.D[plan.Register]
                : State.D[plan.SourceRegister] & State.D[plan.Register];
            State.D[plan.Register] = result;
            SetLogicFlags(result, M68kOperandSize.Long);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteAddLongRegisterOperation(int destinationRegister, int sourceRegister)
        {
            var arithmetic = M68kIntegerSemantics.Add(
                State.D[destinationRegister],
                State.D[sourceRegister],
                M68kOperandSize.Long);
            State.D[destinationRegister] = arithmetic.Value;
            State.SetLongArithmeticFlags(arithmetic.Value, arithmetic.Overflow, arithmetic.Carry);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetFixedBatchInstructionCycles(
            ref M68000FixedBatchContext context,
            int cycles)
            => context.InstructionFloor = Math.Max(
                context.InstructionFloor,
                context.InstructionStart + cycles);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteFixedBatchShortBranch(
            ref M68000FixedBatchContext context,
            int displacement,
            bool retainStartedConditionalFallthrough = false)
        {
            var branchBase = context.ProgramCounter;
            context.PendingInternalCycles += 2;
            if (retainStartedConditionalFallthrough)
            {
                CommitStartedFixedBatchConditionalBranchFallthroughPrefetch(
                    ref context);
            }
            SetFixedBatchInstructionCycles(ref context, 10);
            PrimeFixedBatchBranchTarget(
                ref context,
                unchecked((uint)(branchBase + displacement)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CommitStartedFixedBatchConditionalBranchFallthroughPrefetch(
            ref M68000FixedBatchContext context)
        {
            if (_m68000BusCycleTiming == null ||
                !context.HasPendingPrefetch ||
                !context.PendingPrefetchAddressPhaseIssued ||
                context.PrefetchCount >= 2 ||
                context.PrefetchAddress != context.ProgramCounter ||
                context.PendingPrefetchAddress != unchecked(
                    context.PrefetchAddress + (uint)(context.PrefetchCount * 2)))
            {
                return;
            }

            var pendingInternalCycles = context.PendingInternalCycles;
            context.PendingInternalCycles = 0;
            try
            {
                var readyCycle = TopUpFixedBatchPrefetchOne(ref context);
                context.Cycles = Math.Max(context.Cycles, readyCycle);
                context.RetireBusCycle = Math.Max(context.RetireBusCycle, readyCycle);
            }
            finally
            {
                context.PendingInternalCycles = pendingInternalCycles;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CommitShortConditionalBranchFallthroughPrefetch(
            ref M68000FixedBatchContext context)
        {
            if (context.PrefetchCount == 0)
            {
                context.PrefetchAddress = context.ProgramCounter;
                var selectedReadyCycle = TopUpFixedBatchPrefetchOne(ref context);
                context.RetireBusCycle = Math.Max(
                    context.RetireBusCycle,
                    selectedReadyCycle);
            }

            if (context.PendingInternalCycles != 0)
            {
                context.Cycles += context.PendingInternalCycles;
                context.PendingInternalCycles = 0;
            }

            if (context.PrefetchCount > 0 &&
                context.PrefetchAddress == context.ProgramCounter)
            {
                var selectedReadyCycle = context.PrefetchReadyCycle0;
                context.Cycles = Math.Max(context.Cycles, selectedReadyCycle);
                context.RetireBusCycle = Math.Max(
                    context.RetireBusCycle,
                    selectedReadyCycle);
                if (context.InstructionInterruptSampleCycle == long.MinValue)
                {
                    var timingToken = context.Cycles == selectedReadyCycle
                        ? context.PrefetchTimingToken0
                        : 0;
                    context.InstructionInterruptSample = new M68000InterruptSample(
                        context.Cycles,
                        timingToken);
                    RegisterDeferredInterruptSamples(in context);
                }
            }

            if (context.PrefetchCount < 2)
            {
                var tailReadyCycle = TopUpFixedBatchPrefetchOne(ref context);
                context.RetireBusCycle = Math.Max(
                    context.RetireBusCycle,
                    tailReadyCycle);
            }

            context.SkipRetirePrefetchTopUp = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PrimeFixedBatchBranchTarget(
            ref M68000FixedBatchContext context,
            uint target)
        {
            System.Diagnostics.Debug.Assert((target & 1) == 0);
            context.ProgramCounter = target;
            FlushFixedBatchPrefetch(ref context);
            context.PrefetchAddress = target;
            var targetOpcodeReadyCycle =
                TopUpFixedBatchPrefetchOne(ref context);
            context.InstructionInterruptSample = new M68000InterruptSample(
                targetOpcodeReadyCycle, context.ReadyBusTimingToken);
            RegisterDeferredInterruptSamples(in context);
            var targetExtensionReadyCycle =
                TopUpFixedBatchPrefetchOne(ref context);
            context.RetireBusCycle = Math.Max(
                context.RetireBusCycle,
                targetExtensionReadyCycle);
            context.ExceptionEntryNotBeforeCycle = Math.Max(
                context.ExceptionEntryNotBeforeCycle,
                targetExtensionReadyCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void FlushFixedBatchPrefetch(ref M68000FixedBatchContext context)
        {
            context.PrefetchCount = 0;
            context.HasPendingPrefetch = false;
            context.PendingPrefetchAddress = 0;
            context.PendingPrefetchEarliestCycle = 0;
            context.PendingPrefetchBlocksInstructionEntry = false;
            context.PendingPrefetchAddressPhaseIssued = false;
            context.PrefetchTimingToken0 = 0;
            context.PrefetchTimingToken1 = 0;
            context.PrefetchDeferredBatchEligible0 = false;
            context.PrefetchDeferredBatchEligible1 = false;
            context.ConsumeWithoutPrefetch = false;
            context.SkipRetirePrefetchTopUp = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CompleteFixedBatchInstruction(
            ref M68000FixedBatchContext context,
            PlannedRetireMode retireMode)
        {
            context.PendingInternalCycles = 0;
            if ((context.LastOpcode & 0xFFF8) == 0x4600 &&
                _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames &&
                !_useM68020BriefIndexedAddressing &&
                context.PrefetchCount != 0 && context.PrefetchAddress == context.ProgramCounter)
            {
                // Preserve NOT.B's pre-refill IPL sample across a batch deadline.
                var successorReady = context.PrefetchReadyCycle0;
                context.Cycles = Math.Max(context.Cycles, successorReady);
                context.RetireBusCycle = Math.Max(context.RetireBusCycle, successorReady);
                var timingToken = context.Cycles == successorReady ? context.PrefetchTimingToken0 : 0;
                context.InstructionInterruptSample = new M68000InterruptSample(
                    context.Cycles, timingToken, Immediate: true);
                RegisterDeferredInterruptSamples(in context);
            }

            if (retireMode == PlannedRetireMode.SequentialOneWordRefill)
            {
                System.Diagnostics.Debug.Assert(context.PrefetchCount == 1);
                System.Diagnostics.Debug.Assert(context.PrefetchAddress == context.ProgramCounter);
                TopUpFixedBatchPrefetchAtRetirement(ref context);
            }
            else if (retireMode == PlannedRetireMode.PrefetchHandled)
            {
                System.Diagnostics.Debug.Assert(!context.SkipRetirePrefetchTopUp);
            }
            else if (context.SkipRetirePrefetchTopUp)
            {
                context.SkipRetirePrefetchTopUp = false;
            }
            else
            {
                TopUpFixedBatchPrefetchAtRetirement(ref context);
            }

            if (context.InstructionInterruptSampleCycle == long.MinValue)
            {
                context.InstructionInterruptSample = new M68000InterruptSample(
                    context.ReadyBusCycle,
                    context.ReadyBusTimingToken);
                RegisterDeferredInterruptSamples(in context);
            }

            var completedCycle = Math.Max(context.InstructionFloor, context.RetireBusCycle);
            context.NextBusCycle = Math.Max(context.NextBusCycle, completedCycle);
            context.RetireBusCycle = Math.Max(context.RetireBusCycle, completedCycle);
            if (context.Cycles < completedCycle)
            {
                context.Cycles = completedCycle;
            }

            ResolveDeferredInterruptSamples(ref context);
            context.LastInterruptSample = context.InstructionInterruptSample;
            RegisterDeferredInterruptSamples(in context);
            context.InstructionCycleFloorActive = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void TopUpFixedBatchPrefetchAtRetirement(ref M68000FixedBatchContext context)
        {
            if ((context.ProgramCounter & 1) != 0)
            {
                return;
            }

            if (context.PrefetchCount == 0)
            {
                context.PrefetchAddress = context.ProgramCounter;
            }

            if (context.PrefetchAddress != context.ProgramCounter)
            {
                return;
            }

            // When an instruction drains both queue words, CE000 selects the
            // next opcode before it performs the following IRC transfer.  The
            // IPL poll belongs to that selected opcode phase; the second word
            // remains an irrevocable physical tail but must not move the poll.
            var sampleAfterFirstRefill =
                context.PrefetchCount == 0 &&
                context.InstructionInterruptSampleCycle == long.MinValue;

			while (context.PrefetchCount < 2)
			{
				var busCycleStartDelay =
					_m68000BusCycleTiming?.M68000BusCycleStartDelay ?? 0;
				var earliestCycle = context.HasPendingPrefetch
					? Math.Max(context.PendingPrefetchEarliestCycle, context.NextBusCycle)
					: Math.Max(
						context.Cycles + busCycleStartDelay,
						context.NextBusCycle);
				if (!context.PendingPrefetchAddressPhaseIssued &&
					earliestCycle + 2 > context.InstructionFloor)
                {
                    if (!context.HasPendingPrefetch)
                    {
                        context.HasPendingPrefetch = true;
                        context.PendingPrefetchAddress = unchecked(
                            context.PrefetchAddress + (uint)(context.PrefetchCount * 2));
                        context.PendingPrefetchEarliestCycle = earliestCycle;
                        context.PendingPrefetchBlocksInstructionEntry = false;
                        context.PendingPrefetchAddressPhaseIssued = false;
                    }
                    return;
                }

                var readyCycle = TopUpFixedBatchPrefetchOne(ref context);
                context.RetireBusCycle = Math.Max(context.RetireBusCycle, readyCycle);
                if (sampleAfterFirstRefill && context.PrefetchCount == 1)
                {
                    context.InstructionInterruptSample = new M68000InterruptSample(
                        readyCycle,
                        context.ReadyBusTimingToken);
                    RegisterDeferredInterruptSamples(in context);
                    sampleAfterFirstRefill = false;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long TopUpFixedBatchPrefetchOne(ref M68000FixedBatchContext context)
            => TopUpFixedBatchPrefetchOne(ref context, out _);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long TopUpFixedBatchPrefetchOne(
            ref M68000FixedBatchContext context,
            out long requestedCycle)
        {
            if (context.PrefetchCount >= 2)
            {
                requestedCycle = context.PrefetchReadyCycle1;
                return context.PrefetchReadyCycle1;
            }

            var slot = context.PrefetchCount;
            var address = unchecked(context.PrefetchAddress + (uint)(slot * 2));
            var addressPhaseAlreadyIssued = false;
            var issuedAddressPhaseEarliestCycle = 0L;
            if (context.HasPendingPrefetch)
            {
                System.Diagnostics.Debug.Assert(context.PendingPrefetchAddress == address);
                context.NextBusCycle = Math.Max(
                    context.NextBusCycle,
                    context.PendingPrefetchEarliestCycle);
                addressPhaseAlreadyIssued =
                    context.PendingPrefetchAddressPhaseIssued;
                issuedAddressPhaseEarliestCycle =
                    context.PendingPrefetchEarliestCycle;
                context.HasPendingPrefetch = false;
                context.PendingPrefetchAddress = 0;
                context.PendingPrefetchEarliestCycle = 0;
                context.PendingPrefetchBlocksInstructionEntry = false;
                context.PendingPrefetchAddressPhaseIssued = false;
            }

            var value = ReadFixedBatchPrefetchWord(
                ref context,
                address,
                out var completedCycle,
                out var deferredEligible,
                out requestedCycle,
                addressPhaseAlreadyIssued,
                issuedAddressPhaseEarliestCycle);
            if (slot == 0)
            {
                context.PrefetchWord0 = value;
                context.PrefetchReadyCycle0 = completedCycle;
                context.PrefetchTimingToken0 = context.ReadyBusTimingToken;
                context.PrefetchDeferredBatchEligible0 = deferredEligible;
            }
            else
            {
                context.PrefetchWord1 = value;
                context.PrefetchReadyCycle1 = completedCycle;
                context.PrefetchTimingToken1 = context.ReadyBusTimingToken;
                context.PrefetchDeferredBatchEligible1 = deferredEligible;
            }

            context.PrefetchCount = slot + 1;
            return completedCycle;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort ReadFixedBatchPrefetchWord(
            ref M68000FixedBatchContext context,
            uint address,
            out long completedCycle,
            out bool deferredEligible)
            => ReadFixedBatchPrefetchWord(
                ref context,
                address,
                out completedCycle,
                out deferredEligible,
                out _);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort ReadFixedBatchPrefetchWord(
            ref M68000FixedBatchContext context,
            uint address,
            out long completedCycle,
            out bool deferredEligible,
            out long requestedCycle,
            bool addressPhaseAlreadyIssued = false,
            long issuedAddressPhaseEarliestCycle = 0)
        {
            var busAddress = GetCpuBusAddress(address);
            var cycle = addressPhaseAlreadyIssued
                ? Math.Max(
                    issuedAddressPhaseEarliestCycle,
                    context.NextBusCycle)
                : context.Cycles;
            if (!addressPhaseAlreadyIssued && context.PendingInternalCycles != 0)
            {
                cycle += context.PendingInternalCycles;
                context.PendingInternalCycles = 0;
            }

            if (!addressPhaseAlreadyIssued && _m68000BusCycleTiming != null)
            {
                cycle += _m68000BusCycleTiming.M68000BusCycleStartDelay;
            }

            if (cycle < context.NextBusCycle)
            {
                cycle = context.NextBusCycle;
            }

            requestedCycle = cycle;
            if (context.DirectRunFetch)
            {
                var runWindow = context.DirectRunWindow;
                System.Diagnostics.Debug.Assert(runWindow.ContainsWord(address));
                var directValue = runWindow.ReadWord(address);
                var readyCycle = requestedCycle + runWindow.ReadyCycleOffset;
                context.NextBusCycle = requestedCycle + runWindow.NextBusCycleOffset;
                context.ReadyBusCycle = readyCycle;
                completedCycle = readyCycle;
                deferredEligible = runWindow.DeferredBatchEligible;
                return directValue;
            }

            return ReadFixedBatchBusPrefetchWord(
                ref context,
                busAddress,
                requestedCycle,
                out completedCycle,
                out deferredEligible);
        }

        // The cached-run path above reads from an admitted fetch window. Keep
        // general bus publication and tracing temporaries out of its loop.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private ushort ReadFixedBatchBusPrefetchWord(
            ref M68000FixedBatchContext context,
            uint busAddress,
            long requestedCycle,
            out long completedCycle,
            out bool deferredEligible)
        {
            var cycle = requestedCycle;
            var value = ReadInstructionFetchWord(busAddress, ref cycle, out deferredEligible);
            var timing = GetM68000BusAccessTiming(
                busAddress,
                M68kOperandSize.Word,
                M68kBusAccessKind.CpuInstructionFetch,
                isWrite: false,
                requestedCycle,
                cycle);
            context.NextBusCycle = timing.NextBusCycle;
            context.ReadyBusCycle = timing.ReadyCycle;
            if (deferredEligible &&
                _deferredCpuInstructionTiming is { IsDeferredCpuBusBatchActive: true })
            {
                context.ReadyBusTimingToken =
                    _deferredCpuInstructionTiming.CaptureDeferredCpuInstructionFetchTimingToken();
            }
            completedCycle = timing.ReadyCycle;
            if (_cpuBusPhaseTrace != null)
            {
                RecordFixedBatchCpuBusPhase(
                    in context,
                    busAddress,
                    requestedCycle,
                    timing.ReadyCycle);
            }

            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RecordFixedBatchCpuBusPhase(
            in M68000FixedBatchContext context,
            uint address,
            long requestedCycle,
            long completedCycle)
        {
            var trace = _cpuBusPhaseTrace;
            if (trace == null)
            {
                return;
            }

            if (_m68000BusCycleTiming != null)
            {
                requestedCycle -= _m68000BusCycleTiming.M68000BusCycleStartDelay;
            }

            var phase = new M68kCpuBusPhase(
                context.ActiveInstructionProgramCounter,
                context.InstructionStart,
                context.InstructionEntryBusCycle,
                context.InstructionEntryPrefetchCount,
                context.InstructionEntryReadyCycle0,
                context.InstructionEntryReadyCycle1,
                address,
                M68kOperandSize.Word,
                requestedCycle,
                completedCycle,
                M68kBusAccessKind.CpuInstructionFetch,
                isWrite: false,
                State.StatusRegister);
            trace.RecordCpuBusPhase(in phase);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool HasQueuedFixedPlanPair(bool conservativeLoopOnly = false)
        {
            if (_opcodePlanDispatch == M68kOpcodePlanDispatch.Scalar ||
                State.Halted ||
                State.Stopped ||
                (State.ProgramCounter & 1) != 0 ||
                _prefetchCount != 2 ||
                _prefetchAddress != State.ProgramCounter)
            {
                return false;
            }

            var firstKind = M68kOpcodePlanTable.Kinds[_prefetchWord0];
            return firstKind != M68kOpcodePlanKind.ShortUnconditionalBranch &&
                IsFixedPlanBatchOpcode(_prefetchWord0, firstKind) &&
                (!conservativeLoopOnly || IsConservativeLoopBatchKind(firstKind)) &&
                IsFixedPlanBatchOpcode(
                    _prefetchWord1,
                    M68kOpcodePlanTable.Kinds[_prefetchWord1]) &&
                (!conservativeLoopOnly || IsConservativeLoopBatchKind(
                    M68kOpcodePlanTable.Kinds[_prefetchWord1]));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsConservativeLoopBatchKind(M68kOpcodePlanKind kind)
            => kind is M68kOpcodePlanKind.Nop or
                M68kOpcodePlanKind.ShortUnconditionalBranch;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsFixedPlanBatchOpcode(ushort opcode, M68kOpcodePlanKind kind)
            => IsFixedPlanBatchKind(kind) &&
                (kind != M68kOpcodePlanKind.ShortUnconditionalBranch || (opcode & 1) == 0) &&
                // A register-sourced shift count makes the instruction's cycle
                // cost depend on register state, which breaks the constant
                // cycles-per-iteration invariant that
                // AdvanceCachedFixedPlanRunLoop relies on. Immediate counts are
                // fixed-cost, so only those are admitted; register counts stay
                // on the planned dispatch.
                (kind != M68kOpcodePlanKind.RegisterShift || (opcode & 0x0020) == 0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsFixedPlanBatchKind(M68kOpcodePlanKind kind)
            => kind is
                M68kOpcodePlanKind.Nop or
                M68kOpcodePlanKind.Moveq or
                M68kOpcodePlanKind.ShortUnconditionalBranch or
                M68kOpcodePlanKind.QuickRegister or
                M68kOpcodePlanKind.QuickLongDataRegister or
                M68kOpcodePlanKind.DataRegisterUnary or
                M68kOpcodePlanKind.RegisterShift or
                M68kOpcodePlanKind.DataRegisterLongOrToRegister or
                M68kOpcodePlanKind.DataRegisterLongEorToDestination or
                M68kOpcodePlanKind.DataRegisterLongAndToRegister or
                M68kOpcodePlanKind.DataRegisterLongAddToRegister;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsCurrentPrefetchDeferredCpuBusBatchEligible()
            => _prefetchCount > 0 &&
                _prefetchAddress == State.ProgramCounter &&
                _prefetchDeferredCpuBusBatchEligible0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanEnterDeferredCpuBusBatchInstruction()
        {
            if (_deferredCpuInstructionTiming?.RequiresControlFlowBatchBoundary == true &&
                (IsMemoryFormMoveOpcode(_prefetchWord0) ||
                    IsDeferredCpuBatchControlFlowOpcode(_prefetchWord0)))
            {
                return false;
            }

            if (_prefetchCount < 2 &&
                _hasPendingPrefetch &&
                _pendingPrefetchAddress == unchecked(
                    State.ProgramCounter + (uint)(_prefetchCount * 2)))
            {
                return _instructionFetchWindowBus != null &&
                    (_instructionFetchWindow.ContainsWord(_pendingPrefetchAddress) ||
                        TryGetInstructionFetchWindow(
                            _instructionFetchWindowBus,
                            _pendingPrefetchAddress,
                            out _instructionFetchWindow)) &&
                    _deferredCpuInstructionTiming?.IsDeferredCpuBusBatchEligibleInstructionFetchWindow(
                        in _instructionFetchWindow) == true;
            }

            return IsCurrentPrefetchDeferredCpuBusBatchEligible();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsMemoryFormMoveOpcode(ushort opcode)
        {
            var sizeNibble = opcode >> 12;
            if (sizeNibble is < 1 or > 3)
            {
                return false;
            }

            var sourceMode = (opcode >> 3) & 0x07;
            var destinationMode = (opcode >> 6) & 0x07;
            return sourceMode >= 2 || destinationMode >= 2;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool EnsureDeferredCpuBusBatchPrefetchReady()
        {
            // Batch admission may make a missing opcode ready, but it must not
            // publish a cancellable successor before the instruction chooses
            // its data/prefetch order. A valid head needs no extra bus work.
            if (_prefetchCount == 0 &&
                _hasPendingPrefetch &&
                _pendingPrefetchAddress == State.ProgramCounter)
            {
                if (_instructionFetchWindowBus == null ||
                    (!_instructionFetchWindow.ContainsWord(_pendingPrefetchAddress) &&
                        !TryGetInstructionFetchWindow(
                            _instructionFetchWindowBus,
                            _pendingPrefetchAddress,
                            out _instructionFetchWindow)) ||
                    _deferredCpuInstructionTiming?.IsDeferredCpuBusBatchEligibleInstructionFetchWindow(
                        in _instructionFetchWindow) != true)
                {
                    return false;
                }

                _prefetchAddress = State.ProgramCounter;
                FullPrefetch(State.ProgramCounter);
            }

            return IsCurrentPrefetchDeferredCpuBusBatchEligible();
        }


        private sealed class NoOpInstructionBoundary : IM68kInstructionBoundary
        {
            public static NoOpInstructionBoundary Instance { get; } = new NoOpInstructionBoundary();

            public bool BeforeInstruction()
                => true;

            public void AfterInstruction(long previousCycle, long currentCycle)
            {
                _ = previousCycle;
                _ = currentCycle;
            }
        }

        private int ExecuteInstructionBody(long startCycles)
        {
            var instructionPc = State.ProgramCounter;
            _activeInstructionProgramCounter = instructionPc;
            var consumedFromFullPlannedQueue =
                _opcodePlanDispatch != M68kOpcodePlanDispatch.Scalar &&
                _prefetchCount == 2 &&
                _prefetchAddress == instructionPc;
            var opcode = consumedFromFullPlannedQueue
                ? ConsumeSequentialPlannedOpcodeWord()
                : FetchOpcodeWord();
            State.LastOpcode = opcode;
            State.LastInstructionProgramCounter = instructionPc;
            if (_instructionFrequency.Enabled)
            {
                _instructionFrequency.Record(instructionPc, opcode);
            }

            if (_opcodePlanDispatch != M68kOpcodePlanDispatch.Scalar)
            {
                var retireMode = TryExecutePlannedInstruction(opcode, instructionPc);
                if (retireMode != PlannedRetireMode.Unsupported)
                {
                    if (retireMode == PlannedRetireMode.SequentialOneWordRefill)
                    {
                        return consumedFromFullPlannedQueue
                            ? CompleteSequentialPlannedInstruction(startCycles)
                            : CompleteInstruction(startCycles);
                    }

                    return retireMode == PlannedRetireMode.PrefetchHandled
                        ? CompletePrefetchHandledPlannedInstruction(startCycles)
                        : CompleteInstruction(startCycles);
                }
            }

            // Exception bookkeeping deferred to scalar path only.
            _dataAccessStackedProgramCounter = instructionPc;
            _addressErrorInstructionWord = null;
            _addressErrorIsWriteOverride = null;
            _dataReadFaultAccessKind = M68kBusAccessKind.CpuDataRead;

            RecordPlannedScalarFallback();
            var decoded = DecodeByOpcodeLine(opcode, instructionPc);
            if (decoded)
            {
                return CompleteInstruction(startCycles);
            }

            if ((opcode & 0xF000) == 0xA000)
            {
                RaiseException(10, instructionPc, 34);
                return CompleteInstruction(startCycles);
            }

            if ((opcode & 0xF000) == 0xF000)
            {
                if (opcode == 0xFF00)
                {
                    var token = FetchLong();
                    var returnProgramCounter = State.ProgramCounter;
                    FlushDeferredCpuTimingBoundary();
                    var gateway = _bus.InvokeHostGateway(GetCpuBusAddress(instructionPc), token, State);
                    if (gateway.Handled)
                    {
                        AddInstructionCycles(16);
                        if (gateway.Result != M68kHostGatewayResult.BlockCurrentTask &&
                            !State.Halted && State.ProgramCounter == returnProgramCounter)
                        {
                            SetProgramCounterAndFlushPrefetch(PullLong());
                        }
                        else
                        {
                            CommitIssuedPendingPrefetch();
                            FlushPrefetch();
                        }

                        return CompleteInstruction(startCycles);
                    }

                    SetProgramCounterAndFlushPrefetch(returnProgramCounter);
                }

                RaiseException(11, instructionPc, 34);
                return CompleteInstruction(startCycles);
            }

            RaiseException(4, instructionPc, 34);
            return CompleteInstruction(startCycles);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private PlannedRetireMode TryExecutePlannedInstruction(ushort opcode, uint instructionPc)
        {
            return _opcodePlanDispatch switch
            {
                M68kOpcodePlanDispatch.KindTable => TryExecutePlannedKind(
                    opcode,
                    instructionPc,
                    M68kOpcodePlanTable.Kinds[opcode]),
                M68kOpcodePlanDispatch.PackedPlan => TryExecutePackedPlan(
                    opcode,
                    instructionPc,
                    in M68kOpcodePlanTable.PackedPlans[opcode]),
                _ => PlannedRetireMode.Unsupported
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private PlannedRetireMode TryExecutePlannedKind(ushort opcode, uint instructionPc, M68kOpcodePlanKind kind)
        {
            switch (kind)
            {
                case M68kOpcodePlanKind.Nop:
                    AddInstructionCycles(4);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.Moveq:
                    ExecutePlannedMoveq(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.Branch:
                    ExecutePlannedBranch(opcode, instructionPc);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.ShortUnconditionalBranch:
                    ExecutePlannedShortUnconditionalBranch(opcode, instructionPc);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.Dbcc:
                    ExecutePlannedDbcc(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.QuickRegister:
                    RecordPlannedFast(kind);
                    return ExecutePlannedQuickRegister(opcode);
                case M68kOpcodePlanKind.QuickLongDataRegister:
                    RecordPlannedFast(kind);
                    return ExecutePlannedQuickLongDataRegister(opcode);
                case M68kOpcodePlanKind.Move:
                    ExecutePlannedMove(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.MoveLongPostincrementToData:
                    ExecutePlannedMoveLongPostincrementToData(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.MoveLongDataToPostincrement:
                    ExecutePlannedMoveLongDataToPostincrement(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.MoveLongDataToAbsoluteLong:
                    ExecutePlannedMoveLongDataToAbsoluteLong(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.Immediate:
                    ExecutePlannedImmediate(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.ImmediateBtst:
                    ExecutePlannedImmediateBtst(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.RegisterArithmetic:
                    ExecutePlannedRegisterArithmetic(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.DataRegisterLongOrToRegister:
                    ExecutePlannedOrLongToDataRegister(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.DataRegisterLongEorToDestination:
                    ExecutePlannedEorLongToDataRegister(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.DataRegisterLongAndToRegister:
                    ExecutePlannedAndLongToDataRegister(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.DataRegisterLongAddToRegister:
                    ExecutePlannedAddLongToDataRegister(opcode);
                    RecordPlannedFast(kind);
                    return _skipRetirePrefetchTopUp
                        ? PlannedRetireMode.General
                        : PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.RegisterShift:
                    ExecutePlannedRegisterShift(opcode);
                    RecordPlannedFast(kind);
                    return _skipRetirePrefetchTopUp
                        ? PlannedRetireMode.General
                        : PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.RegisterAddSubExtend:
                    ExecutePlannedRegisterAddSubExtend(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.DataRegisterUnary:
                    ExecuteDataRegisterUnaryOperation(
                        opcode & 0xFF00,
                        opcode & 7,
                        DecodeImmediateSize(opcode));
                    RecordPlannedFast(kind);
                    return _skipRetirePrefetchTopUp
                        ? PlannedRetireMode.General
                        : PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.TestByteDisplacement:
                    ExecutePlannedTestByteDisplacement(opcode, instructionPc);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                default:
                    return PlannedRetireMode.Unsupported;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private PlannedRetireMode TryExecutePackedPlan(ushort opcode, uint instructionPc, in M68kPackedOpcodePlan plan)
        {
            _ = opcode;
            var kind = plan.Kind;
            switch (kind)
            {
                case M68kOpcodePlanKind.Nop:
                    AddInstructionCycles(4);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.Moveq:
                    ExecutePackedMoveq(in plan);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.Branch:
                    ExecutePackedBranch(in plan, instructionPc);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.ShortUnconditionalBranch:
                    ExecutePackedShortUnconditionalBranch(opcode, in plan, instructionPc);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.Dbcc:
                    ExecutePackedDbcc(opcode, in plan);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.QuickRegister:
                    RecordPlannedFast(kind);
                    return ExecutePackedQuickRegister(in plan);
                case M68kOpcodePlanKind.QuickLongDataRegister:
                    RecordPlannedFast(kind);
                    return ExecutePackedQuickLongDataRegister(in plan);
                case M68kOpcodePlanKind.Move:
                    ExecutePackedMove(in plan);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.MoveLongPostincrementToData:
                    ExecutePackedMoveLongPostincrementToData(in plan);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.MoveLongDataToPostincrement:
                    ExecutePackedMoveLongDataToPostincrement(in plan);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.MoveLongDataToAbsoluteLong:
                    ExecutePackedMoveLongDataToAbsoluteLong(in plan);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.Immediate:
                    ExecutePackedImmediate(opcode, in plan);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.ImmediateBtst:
                    ExecutePackedImmediateBtst(opcode, in plan);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.RegisterArithmetic:
                    ExecutePackedRegisterArithmetic(in plan);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                case M68kOpcodePlanKind.DataRegisterLongOrToRegister:
                    ExecutePackedOrLongToDataRegister(in plan);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.DataRegisterLongEorToDestination:
                    ExecutePackedEorLongToDataRegister(in plan);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.DataRegisterLongAndToRegister:
                    ExecutePackedAndLongToDataRegister(in plan);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.DataRegisterLongAddToRegister:
                    ExecutePackedAddLongToDataRegister(in plan);
                    RecordPlannedFast(kind);
                    return _skipRetirePrefetchTopUp
                        ? PlannedRetireMode.General
                        : PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.RegisterShift:
                    ExecutePlannedRegisterShift(opcode);
                    RecordPlannedFast(kind);
                    return _skipRetirePrefetchTopUp
                        ? PlannedRetireMode.General
                        : PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.RegisterAddSubExtend:
                    ExecutePlannedRegisterAddSubExtend(opcode);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.DataRegisterUnary:
                    ExecuteDataRegisterUnaryOperation(plan.Variant << 8, plan.Register, plan.Size);
                    RecordPlannedFast(kind);
                    return _skipRetirePrefetchTopUp
                        ? PlannedRetireMode.General
                        : PlannedRetireMode.SequentialOneWordRefill;
                case M68kOpcodePlanKind.TestByteDisplacement:
                    ExecutePlannedTestByteDisplacement(opcode, instructionPc);
                    RecordPlannedFast(kind);
                    return PlannedRetireMode.General;
                default:
                    return PlannedRetireMode.Unsupported;
            }
        }

        private void ExecutePlannedTestByteDisplacement(ushort opcode, uint instructionPc)
        {
            // Same microsequence as scalar TST.B d16(An), without constructing
            // a general read/write EA operand. No polling reads are coalesced.
            _dataAccessStackedProgramCounter = instructionPc;
            _addressErrorInstructionWord = null;
            _addressErrorIsWriteOverride = null;
            _dataReadFaultAccessKind = M68kBusAccessKind.CpuDataRead;
            var extensionAddress = State.ProgramCounter;
            var displacement = unchecked((short)FetchWord());
            var address = unchecked((uint)(State.A[opcode & 7] + displacement));
            AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
            _dataAccessStackedProgramCounter = extensionAddress;
            _dataReadFaultAccessKind = M68kBusAccessKind.CpuDataRead;
            AddInstructionCyclesFromBase(_instructionCycleFloor, 8);
            var timedTest = _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames;
            if (timedTest)
                SampleM68000IplAtCurrentBusPhase(immediate: true);
            var value = ReadByte(address);
            State.SetSizedLogicFlags(value, M68kOperandSize.Byte);
            if (timedTest)
                CommitRequiredSequentialFinalPrefetch(requireTransferRetirementEdge: true);
            AddInstructionCycles(12);
        }

        private void ExecutePlannedMoveq(ushort opcode)
        {
            ExecuteMoveqRegister((opcode >> 9) & 7, unchecked((sbyte)opcode));
            AddInstructionCycles(4);
        }

        private void ExecutePlannedBranch(ushort opcode, uint instructionPc)
        {
            var branchBase = State.ProgramCounter;
            var displacement = opcode & 0xFF;
            var extensionDisplacement = displacement == 0;
            var condition = (opcode >> 8) & 0x0F;
            var taken = condition == 0 || CheckCondition(condition);
            var dependentWordBra = extensionDisplacement && condition == 0 && !UsesFormatWordExceptionFrames;
            if (!dependentWordBra)
                AddPendingInternalCycles(taken ? 2 : 4);
			if (condition >= 2 && !extensionDisplacement)
			{
				CommitStartedConditionalBranchFallthroughPrefetch();
			}
            _consumeWithoutPrefetch = taken;
            var offset = extensionDisplacement
                ? unchecked((short)FetchWord())
                : unchecked((sbyte)displacement);
            _consumeWithoutPrefetch = false;
            if (dependentWordBra)
                AddPendingInternalCycles(2);
            if (taken)
            {
                var target = unchecked((uint)(branchBase + offset));
                if (_instructionFrequency.Enabled)
                {
                    _instructionFrequency.RecordTakenBranch(
                        instructionPc,
                        opcode,
                        target,
                        extensionDisplacement ? 4 : 2);
                }

                AddInstructionCycles(10);
                BranchToAndRefillTarget(
                    target,
                    branchBase,
                    interruptibleTargetFetch: condition != 1,
                    branchTransitionKind: condition == 0
                        ? M68kBranchInterruptTransitionKind.Unconditional
                        : M68kBranchInterruptTransitionKind.Conditional);
                return;
            }

            AddInstructionCycles(extensionDisplacement ? 12 : 8);
            CompleteConditionalBranchFallthrough(extensionDisplacement);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePlannedShortUnconditionalBranch(ushort opcode, uint instructionPc)
            => ExecuteShortUnconditionalBranch(opcode, unchecked((sbyte)opcode), instructionPc);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePackedShortUnconditionalBranch(
            ushort opcode,
            in M68kPackedOpcodePlan plan,
            uint instructionPc)
            => ExecuteShortUnconditionalBranch(opcode, plan.Displacement, instructionPc);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteShortUnconditionalBranch(ushort opcode, int displacement, uint instructionPc)
        {
            var branchBase = State.ProgramCounter;
			AddPendingInternalCycles(2);
            var target = unchecked((uint)(branchBase + displacement));
            if (_instructionFrequency.Enabled)
            {
                _instructionFrequency.RecordTakenBranch(instructionPc, opcode, target, 2);
            }

            AddInstructionCycles(10);
            BranchToAndRefillTarget(
                target,
                branchBase,
                interruptibleTargetFetch: true,
                branchTransitionKind: M68kBranchInterruptTransitionKind.Unconditional);
        }

        private void ExecutePlannedDbcc(ushort opcode)
        {
            if ((opcode & 0xFFF8) == 0x51C8)
            {
                ExecutePlannedDbra(opcode);
                return;
            }

            var branchBase = State.ProgramCounter;
            var condition = (opcode >> 8) & 0x0F;
            var conditionTrue = CheckCondition(condition);
            AddPendingInternalCycles(conditionTrue ? 4 : 2);
            _consumeWithoutPrefetch = !conditionTrue;
            var displacement = unchecked((short)FetchWord());
            _consumeWithoutPrefetch = false;
            if (!conditionTrue)
            {
                var register = opcode & 7;
                var counter = (ushort)((State.D[register] & 0xFFFF) - 1);
                var target = unchecked((uint)(branchBase + displacement));
                if (counter != 0xFFFF)
                {
                    if (_instructionFrequency.Enabled)
                    {
                        _instructionFrequency.RecordTakenBranch(State.LastInstructionProgramCounter, opcode, target, 4);
                    }

                    AddInstructionCycles(10);
                    TransitionTakenDbccTarget(target, State.ProgramCounter);
                    State.D[register] = (State.D[register] & 0xFFFF_0000) | counter;
                    return;
                }

                State.D[register] = (State.D[register] & 0xFFFF_0000) | counter;
                AddInstructionCycles(14);
                CompleteExpiredDbccRefill(target, State.ProgramCounter);
                return;
            }

            CompleteTrueDbccFallthrough();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePlannedDbra(ushort opcode)
        {
            var branchBase = State.ProgramCounter;
            AddPendingInternalCycles(2);
            _consumeWithoutPrefetch = true;
            var displacement = unchecked((short)FetchWord());
            _consumeWithoutPrefetch = false;
            var register = opcode & 7;
            var counter = (ushort)((State.D[register] & 0xFFFF) - 1);
            var target = unchecked((uint)(branchBase + displacement));
            if (counter != 0xFFFF)
            {
                if (_instructionFrequency.Enabled)
                {
                    _instructionFrequency.RecordTakenBranch(State.LastInstructionProgramCounter, opcode, target, 4);
                }

                AddInstructionCycles(10);
                TransitionTakenDbccTarget(target, State.ProgramCounter);
                State.D[register] = (State.D[register] & 0xFFFF_0000) | counter;
                return;
            }

            State.D[register] = (State.D[register] & 0xFFFF_0000) | counter;
            AddInstructionCycles(14);
            CompleteExpiredDbccRefill(target, State.ProgramCounter);
        }

        private PlannedRetireMode ExecutePlannedQuickRegister(ushort opcode)
        {
            return CompleteRegisterQuickArithmetic(ExecuteQuickRegisterOperation(
                (uint)((opcode >> 9) & 7),
                DecodeQuickSize(opcode),
                (opcode >> 3) & 7,
                opcode & 7,
                (opcode & 0x0100) != 0));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private PlannedRetireMode ExecutePlannedQuickLongDataRegister(ushort opcode)
        {
            var count = (opcode >> 9) & 7;
            return ExecuteQuickLongDataRegister(
                opcode & 7,
                count == 0 ? 8u : (uint)count,
                (opcode & 0x0100) != 0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private PlannedRetireMode ExecutePackedQuickLongDataRegister(in M68kPackedOpcodePlan plan)
            => ExecuteQuickLongDataRegister(plan.DestinationRegister, plan.QuickValue, plan.Variant != 0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private PlannedRetireMode ExecuteQuickLongDataRegister(int register, uint count, bool subtract)
        {
            ExecuteQuickLongDataRegisterOperation(register, count, subtract);
            return CompleteRegisterQuickArithmetic(8);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private PlannedRetireMode CompleteRegisterQuickArithmetic(int cycles)
        {
            if (cycles == 8 && _m68000BusCycleTiming is not null && !_useM68020BriefIndexedAddressing)
            {
                // Long arithmetic refills IRC before the four internal clocks.
                CompleteM68000PrefetchWithInternalTail(8, 4, sampleIplBeforeFetch: true);
                return PlannedRetireMode.General;
            }

            AddInstructionCycles(cycles);
            return PlannedRetireMode.SequentialOneWordRefill;
        }

        private void ExecutePlannedMove(ushort opcode)
        {
            var size = DecodePlannedMoveSize(opcode);
            var sourceMode = (opcode >> 3) & 7;
            var sourceRegister = opcode & 7;
            var destinationMode = (opcode >> 6) & 7;
            var destinationRegister = (opcode >> 9) & 7;
            SampleMoveImmediatePostincrementIpl(sourceMode, sourceRegister, destinationMode, size);
            if ((sourceMode == 3 || destinationMode == 3) &&
                TryExecuteMoveFast(sourceMode, sourceRegister, destinationMode, destinationRegister, size))
            {
                return;
            }

            if (sourceMode == 5 && destinationMode == 0)
            {
                ExecuteMoveDisplacementToData(sourceRegister, destinationRegister, size);
                return;
            }

            var moveWritesMemory = destinationMode != 1 && destinationMode != 0;
            var source = ResolvePlannedEaWithoutPrefetchTopUp(
                sourceMode,
                sourceRegister,
                size,
                completeWordPostIncrementBeforeRead: size == M68kOperandSize.Word);
            if (size == M68kOperandSize.Word && !source.IsRegister)
            {
                AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
            }

            var refillAfterAbsoluteLongWrite = M68000MoveRefillsAfterAbsoluteLongWrite(
                sourceMode, sourceRegister, destinationMode, destinationRegister, size);
            var sampleIplBetweenWords =
                PrepareMoveSourceRead(sourceMode, sourceRegister, destinationMode, size, source.Address);
            var value = ReadPlannedEaValue(in source, sampleIplBetweenWords,
                splitLongword: destinationMode == 3 && IsTimedM68000LongMove(size));
            if (!moveWritesMemory && (sampleIplBetweenWords ||
                (IsTimedM68000LongMove(size) && sourceMode == 7 && sourceRegister == 4)))
            {
                SampleM68000IplAtCurrentBusPhase();
                CompleteM68000LongMoveToRegister(destinationMode, destinationRegister, value, source.EaCycles);
                return;
            }
            if (!moveWritesMemory)
            {
                PrefetchFallthroughAfterMoveSourceRead(
                    sampleIplAfterDataPhase:
                        size == M68kOperandSize.Word &&
                        sourceMode == 2 &&
                        destinationMode == 0);
            }
            var updateNegativeZeroBeforeWrite =
                (size == M68kOperandSize.Word && destinationMode is 2 or 3 or 4 or 5 or 6 or 7) ||
                (size == M68kOperandSize.Long &&
                ((sourceMode == 4 && destinationMode is not 2 and not 3) ||
                    (sourceMode == 3 && destinationMode == 6) ||
                    destinationMode == 4 || destinationMode == 6 ||
                    (sourceMode == 2 && destinationMode == 5) ||
                    (sourceMode == 3 && destinationMode == 5) ||
                    (sourceMode == 5 && destinationMode == 5) ||
                    (sourceMode == 6 && destinationMode == 5) ||
                    (sourceMode == 7 && sourceRegister == 4 && destinationMode == 5) ||
                    (sourceMode == 7 && sourceRegister == 3 && destinationMode == 5) ||
                    (sourceMode == 7 && sourceRegister == 1 && destinationMode == 5) ||
                    (sourceMode == 0 && destinationMode == 5) ||
                    (sourceMode == 1 && destinationMode == 5) ||
                    (destinationMode == 7 && destinationRegister <= 1 &&
                        (sourceMode != 3 || destinationRegister == 0))));
            var updateZeroBeforeWrite = size == M68kOperandSize.Long &&
                ((sourceMode == 5 && sourceRegister == 7) ||
                    (sourceMode == 4 && destinationMode == 2 &&
                        !(destinationRegister <= 1 || (destinationRegister == 6 && sourceRegister == 0))) ||
                    (sourceMode == 7 && sourceRegister == 1 && destinationMode == 2));
            var updateLowWordNegativeBeforeWrite = size == M68kOperandSize.Long &&
                ((sourceMode == 6 && destinationMode is 2 or 3) ||
                    (sourceMode == 2 && (destinationMode == 3 ||
                        (destinationMode == 2 && destinationRegister == 2) ||
                        (sourceRegister == 7 && destinationMode == 2))) ||
                    (sourceMode == 3 && (destinationMode is 2 or 3 || (destinationMode == 7 && destinationRegister == 1))) ||
                    (sourceMode == 4 && destinationMode == 3) ||
                    (sourceMode == 5 && destinationMode is 2 or 3) ||
                    (sourceMode == 7 && sourceRegister == 0 && destinationMode == 3) ||
                    (sourceMode == 7 && sourceRegister == 2 && destinationMode == 2 && destinationRegister == 6) ||
                    (sourceMode == 7 && sourceRegister == 2 && destinationMode is 3 or 5));
            var clearNegativeZeroBeforeWrite = size == M68kOperandSize.Long &&
                destinationMode == 2 &&
                ((sourceMode == 4 &&
                        (destinationRegister <= 1 || (destinationRegister == 6 && sourceRegister == 0))) ||
                    (sourceMode == 2 && sourceRegister != 7 && destinationRegister != 2) ||
                    (sourceMode == 7 && sourceRegister is 2 or 3 &&
                        !(sourceRegister == 2 && destinationRegister == 6)));
            var preserveOverflowUntilSuccessfulWrite = size == M68kOperandSize.Long &&
                ((destinationMode == 6 && sourceMode is 0 or 1) ||
                    (sourceMode == 0 && destinationMode == 5) ||
                    (sourceMode == 1 && destinationMode == 5) ||
                    (sourceMode == 7 && sourceRegister == 4 && destinationMode == 5));
            var preserveCarryUntilSuccessfulWrite = size == M68kOperandSize.Long &&
                ((destinationMode == 6 && destinationRegister != 7 && sourceMode is 0 or 1) ||
                    (sourceMode == 0 && destinationMode == 6) ||
                    (sourceMode == 1 && destinationMode == 6) ||
                    (sourceMode == 0 && destinationMode == 5) ||
                    (sourceMode == 1 && destinationMode == 5));
            var deferConditionCodesUntilSuccessfulWrite = size == M68kOperandSize.Long &&
                ((sourceMode == 7 && sourceRegister == 4 && destinationMode is 2 or 3) ||
                    (sourceMode is 0 or 1 && destinationMode is 2 or 3));
            var addressErrorStackedProgramCounterOffset =
                GetMoveDestinationAddressErrorStackedProgramCounterOffset(size, sourceMode, destinationMode, destinationRegister);
            if (!PrepareM68000MoveDestination(sourceMode, destinationMode, size) &&
                moveWritesMemory && destinationMode == 4)
            {
                PrefetchFallthroughAfterMoveSourceRead();
            }

            var destination = moveWritesMemory
                ? ResolvePlannedEaWithoutPrefetchTopUp(
                    destinationMode,
                    destinationRegister,
                    size,
                    write: true,
                    addressErrorStackedProgramCounterOffset: addressErrorStackedProgramCounterOffset)
                : ResolvePlannedEa(
                    destinationMode,
                    destinationRegister,
                    size,
                    write: true,
                    addressErrorStackedProgramCounterOffset: addressErrorStackedProgramCounterOffset);
            if (destinationMode != 1)
            {
                if (!preserveOverflowUntilSuccessfulWrite && !deferConditionCodesUntilSuccessfulWrite)
                {
                    State.SetFlag(M68kCpuState.Overflow, false);
                }

                if (!deferConditionCodesUntilSuccessfulWrite)
                {
                    if (!preserveCarryUntilSuccessfulWrite)
                    {
                        State.SetFlag(M68kCpuState.Carry, false);
                    }

                    if (updateNegativeZeroBeforeWrite)
                    {
                        State.SetNegativeZero(value, size);
                    }
                    else if (updateZeroBeforeWrite)
                    {
                        State.SetFlag(M68kCpuState.Zero, (value & M68kCpuState.Mask(size)) == 0);
                    }
                    else if (updateLowWordNegativeBeforeWrite)
                    {
                        State.SetFlag(M68kCpuState.Negative, (value & 0x8000) != 0);
                        State.SetFlag(M68kCpuState.Zero, false);
                    }
                    else if (clearNegativeZeroBeforeWrite)
                    {
                        State.SetFlag(M68kCpuState.Negative, false);
                        State.SetFlag(M68kCpuState.Zero, false);
                    }
                }
            }

            if (size == M68kOperandSize.Word && destinationMode == 4)
            {
                UsePrefetchedInstructionWordForAddressErrorFrame();
            }

            if (size == M68kOperandSize.Word && destinationMode != 4 && !destination.IsRegister && (destination.Address & 1) != 0)
            {
                AddInstructionCycles(GetMoveWordDestinationWriteFaultCycles(source.EaCycles, destinationMode, destinationRegister));
            }
            else if (size == M68kOperandSize.Word && destinationMode == 4 && !destination.IsRegister && (destination.Address & 1) != 0)
            {
                AddInstructionCycles(EstimateMoveCycles(source.EaCycles, destinationMode, destinationRegister, size) + 4);
            }
            else if (size == M68kOperandSize.Long && !destination.IsRegister && (destination.Address & 1) != 0)
            {
                var cycles = EstimateMoveCycles(source.EaCycles, destinationMode, destinationRegister, size);
                AddInstructionCycles(GetMoveLongDestinationWriteFaultCycles(cycles, destinationMode, destinationRegister));
            }

            if (moveWritesMemory &&
                !destination.IsRegister &&
                MoveDestinationHasExtensionWord(destinationMode, destinationRegister) &&
                !refillAfterAbsoluteLongWrite)
            {
                PrefetchNextOpcodeBeforeMoveMemoryWriteback(
                    sampleIplBeforeWrite: size == M68kOperandSize.Long && sourceMode == 1 &&
                        destinationMode == 5 && (destination.Address & 1) == 0);
            }

            SampleMoveIplBeforeWriteback(size, sourceMode, sourceRegister, destinationMode, destination.Address);
            WritePlannedEaValue(in destination, value, moveIplSample:
                GetM68000LongMoveIplSample(size, sourceMode, sourceRegister, destinationMode, destinationRegister));
            if (refillAfterAbsoluteLongWrite)
            {
                CompleteM68000MovePrefetchAfterAbsoluteLongWrite(sampleIplAfterWriteback: size != M68kOperandSize.Long);
            }
            else if (moveWritesMemory && destinationMode != 4 && !destination.IsRegister)
            {
                PrefetchFallthroughAfterMemoryWriteback();
            }

            if (destinationMode != 1 && deferConditionCodesUntilSuccessfulWrite)
            {
                State.SetNegativeZero(value, size);
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
            }
            else if (destinationMode != 1 && (updateZeroBeforeWrite || updateLowWordNegativeBeforeWrite))
            {
                State.SetNegativeZero(value, size);
            }
            else if (destinationMode != 1 && !updateNegativeZeroBeforeWrite && !updateZeroBeforeWrite)
            {
                State.SetNegativeZero(value, size);
            }
            else if (destinationMode != 1 && preserveOverflowUntilSuccessfulWrite)
            {
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
            }

            AddInstructionCycles(EstimateMoveCycles(source.EaCycles, destinationMode, destinationRegister, size));
        }

        private static int GetMoveDestinationAddressErrorStackedProgramCounterOffset(
            M68kOperandSize size,
            int sourceMode,
            int destinationMode,
            int destinationRegister)
        {
            if (size == M68kOperandSize.Word && destinationMode is 2 or 3 or 5 or 6)
            {
                return 2;
            }

            if (size == M68kOperandSize.Word && destinationMode == 7 && destinationRegister == 1)
            {
                return sourceMode is 0 or 1 ? 0 : -2;
            }

            if (size != M68kOperandSize.Long)
            {
                return 0;
            }

            if (destinationMode is 2 or 3)
            {
                return 2;
            }

            return destinationMode == 7 && destinationRegister == 1 && sourceMode is not 0 and not 1
                ? -2
                : 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ExecuteMoveDisplacementToData(
            int sourceRegister,
            int destinationRegister,
            M68kOperandSize size)
        {
            var sampleIplBetweenWords = PrepareM68000LongMemoryOperand(5, sourceRegister, size);
            var value = ReadDisplacementMemory(sourceRegister, size, sampleIplBetweenWords: sampleIplBetweenWords);
            if (sampleIplBetweenWords)
            {
                CompleteM68000LongMoveToRegister(0, destinationRegister, value, GetEaOperandCycles(5, sourceRegister, size));
                return;
            }
            PrefetchFallthroughAfterMoveSourceRead();
            WriteDataRegisterSized(destinationRegister, value, size);
            SetLogicFlags(value, size);
            AddInstructionCycles(EstimateMoveCycles(GetEaOperandCycles(5, sourceRegister, size), 0, destinationRegister, size));
        }

        private void CompleteM68000LongMoveToRegister(int destinationMode, int destinationRegister, uint value, int sourceEaCycles)
        {
            if (destinationMode == 0)
            {
                State.D[destinationRegister] = value;
                SetLogicFlags(value, M68kOperandSize.Long);
            }
            else
            {
                SetAddressRegister(destinationRegister, value);
            }

            // The move is visible before a fault on the successor fetch.
            PrefetchFallthroughAfterMoveSourceRead();
            AddInstructionCycles(4 + sourceEaCycles);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool TryExecuteMoveFast(
            int sourceMode,
            int sourceRegister,
            int destinationMode,
            int destinationRegister,
            M68kOperandSize size)
        {
            if (sourceMode == 3)
            {
                if (destinationMode == 3)
                {
                    ExecuteMovePostincrementToPostincrement(sourceRegister, destinationRegister, size);
                    return true;
                }

                if (destinationMode == 0)
                {
                    ExecuteMovePostincrementToData(sourceRegister, destinationRegister, size);
                    return true;
                }
            }
            else if (sourceMode == 0 && destinationMode == 3)
            {
                ExecuteMoveDataToPostincrement(sourceRegister, destinationRegister, size);
                return true;
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteMovePostincrementToPostincrement(
            int sourceRegister,
            int destinationRegister,
            M68kOperandSize size)
        {
            var value = ReadPostincrement(sourceRegister, size, splitLongword: IsTimedM68000LongMove(size));
            if (size == M68kOperandSize.Word)
            {
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
                State.SetNegativeZero(value, size);
            }
            else if (size == M68kOperandSize.Long)
            {
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
                State.SetFlag(M68kCpuState.Negative, (value & 0x8000) != 0);
                State.SetFlag(M68kCpuState.Zero, false);
            }
            else
            {
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
            }

            AddMovePostincrementWriteFaultFloor(GetEaOperandCycles(3, sourceRegister, size), destinationRegister, size);
            if (size == M68kOperandSize.Long) SampleM68000IplAtCurrentBusPhase(immediate: true);
            WritePostincrement(destinationRegister, value, size);
            PrefetchFallthroughAfterMoveSourceRead();
            State.SetNegativeZero(value, size);
            AddInstructionCycles(EstimateMoveCycles(GetEaOperandCycles(3, sourceRegister, size), 3, destinationRegister, size));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteMovePostincrementToData(
            int sourceRegister,
            int destinationRegister,
            M68kOperandSize size)
        {
            var timedPostincrement = IsM68000TimedPostincrementMove(size);
            var sampleIplBetweenWords = PrepareM68000LongMemoryOperand(3, sourceRegister, size);
            if (timedPostincrement)
                SampleM68000IplAtCurrentBusPhase(immediate: true);
            var value = ReadPostincrement(sourceRegister, size, sampleIplBetweenWords,
                sampleIplOnReadWait: timedPostincrement);
            WriteDataRegisterSized(destinationRegister, value, size);
            SetLogicFlags(value, size);
            if (timedPostincrement || sampleIplBetweenWords)
            {
                // Require the final refill before retirement. The bus tail
                // still constrains the next operand after the word is ready.
                PrefetchFallthroughAfterMoveSourceRead();
            }

            AddInstructionCycles(EstimateMoveCycles(GetEaOperandCycles(3, sourceRegister, size), 0, destinationRegister, size));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsM68000TimedPostincrementMove(M68kOperandSize size)
            => size != M68kOperandSize.Long && _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteMoveDataToPostincrement(
            int sourceRegister,
            int destinationRegister,
            M68kOperandSize size)
        {
            var value = ReadDataRegisterSized(sourceRegister, size);
            if (size == M68kOperandSize.Word)
            {
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
                State.SetNegativeZero(value, size);
                AddMovePostincrementWriteFaultFloor(0, destinationRegister, size);
                AddInstructionCycles(8);
                WritePostincrement(destinationRegister, value, size);
                PrefetchFallthroughAfterMoveSourceRead();
                return;
            }
            else if (size == M68kOperandSize.Long)
            {
                SampleM68000IplAtCurrentBusPhase(immediate: true);
                WritePostincrement(destinationRegister, value, size);
                PrefetchFallthroughAfterMoveSourceRead();
                SetLogicFlags(value, size);
            }
            else
            {
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
                WritePostincrement(destinationRegister, value, size);
                PrefetchFallthroughAfterMoveSourceRead();
                State.SetNegativeZero(value, size);
            }

            AddInstructionCycles(size == M68kOperandSize.Long ? 12 : 8);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ReadPostincrement(int register, M68kOperandSize size,
            bool sampleIplBetweenWords = false, bool splitLongword = false, bool sampleIplOnReadWait = false)
        {
            return size switch
            {
                M68kOperandSize.Byte => ReadPostincrementByte(register, sampleIplOnReadWait),
                M68kOperandSize.Word => ReadPostincrementWord(register, sampleIplOnReadWait),
                _ => ReadPostincrementLong(register, sampleIplBetweenWords, splitLongword)
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ReadPostincrementByte(int register, bool sampleIplOnReadWait = false)
        {
            var address = State.A[register];
            _dataAccessStackedProgramCounter = State.ProgramCounter;
            _dataReadFaultAccessKind = M68kBusAccessKind.CpuDataRead;
            var value = ReadByte(address, sampleIplOnReadWait);
            SetAddressRegister(register, unchecked(address + AddressIncrement(register, M68kOperandSize.Byte)));
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ReadPostincrementWord(int register, bool sampleIplOnReadWait = false)
        {
            var address = State.A[register];
            _dataAccessStackedProgramCounter = State.ProgramCounter;
            _dataReadFaultAccessKind = M68kBusAccessKind.CpuDataRead;
            if ((address & 1) != 0)
            {
                AddInstructionCycles(8);
            }
            else if (_instructionCycleFloor < _instructionCycleStart + 4)
            {
                AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
            }

            SetAddressRegister(register, unchecked(address + 2));
            return ReadWord(address, sampleIplOnReadWait);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ReadPostincrementLong(int register, bool sampleIplBetweenWords = false, bool splitLongword = false)
        {
            var address = State.A[register];
            _dataAccessStackedProgramCounter = State.ProgramCounter;
            _dataReadFaultAccessKind = M68kBusAccessKind.CpuDataRead;
            if ((address & 1) != 0)
            {
                AddInstructionCycles(8);
            }

            var value = sampleIplBetweenWords
                ? ReadLongWithIplSampleBetweenWords(address, immediateIpl: true)
                : ReadLong(address, splitLongword);
            SetAddressRegister(register, unchecked(address + 4));
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WritePostincrement(int register, uint value, M68kOperandSize size)
        {
            if (size == M68kOperandSize.Byte)
            {
                WritePostincrementByte(register, value);
            }
            else if (size == M68kOperandSize.Word)
            {
                WritePostincrementWord(register, value);
            }
            else
            {
                WritePostincrementLong(register, value);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddMovePostincrementWriteFaultFloor(int sourceEaCycles, int destinationRegister, M68kOperandSize size)
        {
            if (size == M68kOperandSize.Word && (State.A[destinationRegister] & 1) != 0)
            {
                AddInstructionCycles(EstimateMoveCycles(sourceEaCycles, 3, destinationRegister, size));
            }
            else if (size == M68kOperandSize.Long && (State.A[destinationRegister] & 1) != 0)
            {
                AddInstructionCycles(EstimateMoveCycles(sourceEaCycles, 3, destinationRegister, size) - 4);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WritePostincrementByte(int register, uint value)
        {
            var address = State.A[register];
            _dataAccessStackedProgramCounter = State.ProgramCounter;
            WriteByte(address, (byte)value);
            SetAddressRegister(register, unchecked(address + AddressIncrement(register, M68kOperandSize.Byte)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WritePostincrementWord(int register, uint value)
        {
            var address = State.A[register];
            _dataAccessStackedProgramCounter = State.ProgramCounter + 2;
            WriteWord(address, (ushort)value);
            SetAddressRegister(register, unchecked(address + 2));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WritePostincrementLong(int register, uint value)
        {
            var address = State.A[register];
            _dataAccessStackedProgramCounter = State.ProgramCounter + 2;
            WriteLong(address, value);
            SetAddressRegister(register, unchecked(address + 4));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ReadDataRegisterSized(int register, M68kOperandSize size)
            => State.D[register] & M68kCpuState.Mask(size);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteDataRegisterSized(int register, uint value, M68kOperandSize size)
            => WriteDataRegister(register, value, size);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ReadDisplacementMemory(int register, M68kOperandSize size,
            bool sampleIplBeforeRead = false, bool sampleIplBetweenWords = false)
        {
            var extensionAddress = State.ProgramCounter;
            var displacement = unchecked((short)FetchWord());
            var address = unchecked((uint)(State.A[register] + displacement));
            _dataAccessStackedProgramCounter = extensionAddress;
            _dataReadFaultAccessKind = M68kBusAccessKind.CpuDataRead;
            if (size == M68kOperandSize.Word && (address & 1) != 0)
            {
                AddInstructionCycles(12);
            }
            else if (size == M68kOperandSize.Long && (address & 1) != 0)
            {
                AddInstructionCycles(12);
            }
            else if (sampleIplBeforeRead)
            {
                SampleM68000IplAtCurrentBusPhase(immediate: true);
            }

            return ReadMemorySized(address, size, sampleIplBetweenWords);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ReadMemorySized(uint address, M68kOperandSize size, bool sampleIplBetweenWords = false)
        {
            return size switch
            {
                M68kOperandSize.Byte => ReadByte(address),
                M68kOperandSize.Word => ReadWord(address),
                _ when sampleIplBetweenWords => ReadLongWithIplSampleBetweenWords(address, immediateIpl: true),
                _ => ReadLong(address)
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePlannedMoveLongPostincrementToData(ushort opcode)
            => ExecuteMovePostincrementToData(opcode & 7, (opcode >> 9) & 7, M68kOperandSize.Long);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePlannedMoveLongDataToPostincrement(ushort opcode)
            => ExecuteMoveLongDataToPostincrement(opcode & 7, (opcode >> 9) & 7);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePlannedMoveLongDataToAbsoluteLong(ushort opcode)
            => ExecuteMoveLongDataToAbsoluteLong(opcode & 7);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePackedMoveLongDataToAbsoluteLong(in M68kPackedOpcodePlan plan)
            => ExecuteMoveLongDataToAbsoluteLong(plan.SourceRegister);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteMoveLongDataToAbsoluteLong(int sourceRegister)
        {
            var destinationAddress = FetchLongWithoutPrefetchTopUp();
            var value = State.D[sourceRegister];
            _dataAccessStackedProgramCounter = State.ProgramCounter;
            State.SetNegativeZeroLong(value);
            State.SetFlag(M68kCpuState.Overflow, false);
            State.SetFlag(M68kCpuState.Carry, false);

            if ((destinationAddress & 1) != 0)
            {
                AddInstructionCycles(GetMoveLongDestinationWriteFaultCycles(20, 7, 1));
            }

            PrefetchFallthroughBeforeMemoryWriteback();
            WriteLong(destinationAddress, value, GetM68000LongMoveIplSample(M68kOperandSize.Long, 0, sourceRegister, 7, 1));
            PrefetchFallthroughAfterMoveSourceRead();
            AddInstructionCycles(20);
        }

        private void ExecutePlannedImmediate(ushort opcode)
        {
            if ((opcode & 0xFFF8) == 0x0200)
            {
                ExecutePlannedAndiByteDataRegister(opcode);
                return;
            }

            var size = DecodeImmediateSize(opcode);
            var mode = (opcode >> 3) & 7;
            var register = opcode & 7;
            var isCompare = (opcode & 0xFF00) == 0x0C00;
            var writesEffectiveAddress = !isCompare;
            var operation = opcode & 0xFF00;
            var longImmediateRegisterArithmetic =
                mode == 0 &&
                size == M68kOperandSize.Long &&
                operation is 0x0400 or 0x0600;
            var immediate = FetchImmediate(size, longImmediateRegisterArithmetic);
            if (mode == 0 && !longImmediateRegisterArithmetic)
            {
                SampleM68000IplAtQueuedOpcode();
            }
            AddInstructionCycles(GetImmediateFetchCycles(size));
            var timedLongMemory = PrepareM68000LongMemoryOperand(mode, register, size);
            var addressErrorStackedProgramCounterOffset = writesEffectiveAddress &&
                size == M68kOperandSize.Long &&
                mode is 4 or 5 or 6
                    ? -2
                    : 0;
            var destinationEa = ResolvePlannedEa(
                mode,
                register,
                size,
                write: writesEffectiveAddress,
                completeWordPostIncrementBeforeRead: size == M68kOperandSize.Word,
                addressErrorStackedProgramCounterOffset: addressErrorStackedProgramCounterOffset);
            if (writesEffectiveAddress && size == M68kOperandSize.Long && mode == 4)
            {
                SetAddressRegister(register, destinationEa.Address);
            }

            if (size != M68kOperandSize.Long && !destinationEa.IsRegister)
            {
                AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
            }

            var prefetchBeforeWriteback = writesEffectiveAddress && !destinationEa.IsRegister;
            var destination = ReadPlannedEaValue(in destinationEa, timedLongMemory);
            if (prefetchBeforeWriteback)
            {
                PrefetchFallthroughBeforeMemoryWriteback();
            }


            switch (opcode & 0xFF00)
            {
                case 0x0000:
                    destination |= immediate;
                    WritePlannedEaValue(in destinationEa, destination, readModifyWrite: true);
                    SetLogicFlags(destination, size);
                    break;
                case 0x0200:
                    destination &= immediate;
                    WritePlannedEaValue(in destinationEa, destination, readModifyWrite: true);
                    SetLogicFlags(destination, size);
                    break;
                case 0x0400:
                    destination = Subtract(destination, immediate, size, setExtend: true);
                    WritePlannedEaValue(in destinationEa, destination, readModifyWrite: true);
                    break;
                case 0x0600:
                    destination = Add(destination, immediate, size, setExtend: true);
                    WritePlannedEaValue(in destinationEa, destination, readModifyWrite: true);
                    break;
                case 0x0A00:
                    destination ^= immediate;
                    WritePlannedEaValue(in destinationEa, destination, readModifyWrite: true);
                    SetLogicFlags(destination, size);
                    break;
                default:
                    _ = Subtract(destination, immediate, size, setExtend: false, storeResult: false);
                    break;
            }

            var nominalCycles = isCompare
                ? GetCmpiCycles(size, mode, register)
                : GetImmediateAluCycles(mode, register, size);
            if (mode == 0 && size == M68kOperandSize.Long && _m68000BusCycleTiming is not null)
            {
                CompleteM68000PrefetchWithInternalTail(nominalCycles, isCompare ? 2 : 4);
                return;
            }

            if (!_useM68020BriefIndexedAddressing && (mode == 0 || isCompare))
            {
                CommitRequiredSequentialFinalPrefetch();
            }

            AddInstructionCycles(nominalCycles);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePlannedAndiByteDataRegister(ushort opcode)
        {
            var register = opcode & 7;
            var immediate = FetchImmediate(M68kOperandSize.Byte);
            SampleM68000IplAtQueuedOpcode();
            var result = (State.D[register] & 0xFF) & immediate;
            WriteDataRegister(register, result, M68kOperandSize.Byte);
            SetLogicFlags(result, M68kOperandSize.Byte);
            if (!_useM68020BriefIndexedAddressing)
            {
                CommitRequiredSequentialFinalPrefetch();
            }
            AddInstructionCycles(8);
        }

        private void ExecutePlannedImmediateBtst(ushort opcode)
        {
            if ((opcode & 0xFFF8) == 0x0810)
            {
                ExecutePlannedBtstImmediateAddressIndirect(opcode);
                return;
            }

            var mode = (opcode >> 3) & 7;
            var register = opcode & 7;
            if (mode == 0)
            {
                ExecuteM68000ImmediateRegisterBtst(register);
                return;
            }

            var bit = FetchWord() & 31;
            ChargeM68000IndexedBtstAddressCycles(mode, register);
            var bitEa = ResolvePlannedEa(mode, register, M68kOperandSize.Byte);
            SampleM68000IplAtCurrentBusPhase(immediate: !UsesFormatWordExceptionFrames);
            var value = ReadPlannedEaValue(in bitEa);
            var maskedBit = bit & 7;
            State.SetFlag(M68kCpuState.Zero, (value & (1u << (int)maskedBit)) == 0);
            if (!_useM68020BriefIndexedAddressing)
                CommitRequiredSequentialFinalPrefetch();
            AddInstructionCycles(GetImmediateBtstCycles(mode, register));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePlannedBtstImmediateAddressIndirect(ushort opcode)
        {
            var register = opcode & 7;
            var bit = FetchWord() & 7;
            SampleM68000IplAtCurrentBusPhase(immediate: !UsesFormatWordExceptionFrames);
            var value = ReadByte(State.A[register]);
            State.SetFlag(M68kCpuState.Zero, (value & (1u << (int)bit)) == 0);
            if (!_useM68020BriefIndexedAddressing)
                CommitRequiredSequentialFinalPrefetch();
            AddInstructionCycles(GetImmediateBtstCycles(2, register));
        }

        private void ExecutePlannedRegisterArithmetic(ushort opcode)
        {
            var line = opcode >> 12;
            var opmode = (opcode >> 6) & 7;
            var register = (opcode >> 9) & 7;
            var sourceRegister = opcode & 7;
            var sourceMode = (opcode >> 3) & 7;
            var size = DecodePlannedRegisterArithmeticSize(opmode);
            if (sourceMode != 0)
            {
                ExecuteRegisterArithmeticEaToData(line, opmode, sourceMode, sourceRegister, register, size);
                return;
            }

            ExecuteDataRegisterArithmetic(line, opmode, sourceRegister, register, size);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePlannedRegisterShift(ushort opcode)
            => CompleteRegisterShift(ExecutePlannedRegisterShiftWithoutCycles(opcode));

        private void CompleteRegisterShift(int cycles)
        {
            if (UsesFormatWordExceptionFrames)
            {
                AddInstructionCycles(cycles);
                return;
            }

            CompleteM68000PrefetchWithInternalTail(cycles, cycles - 4, sampleIplBeforeFetch: true);
        }

        /// <summary>
        /// The register and condition-code effect of a register shift or rotate
        /// without charging retirement cycles, for callers that account cycles
        /// through the fixed-plan batch context instead.
        /// </summary>
        /// <returns>The retirement cycles for the instruction.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int ExecutePlannedRegisterShiftWithoutCycles(ushort opcode)
        {
            var register = opcode & 7;
            var size = ((opcode >> 6) & 3) switch
            {
                0 => M68kOperandSize.Byte,
                1 => M68kOperandSize.Word,
                _ => M68kOperandSize.Long
            };
            var count = (opcode >> 9) & 7;
            if ((opcode & 0x0020) != 0)
            {
                count = (int)(State.D[count] & 63);
            }
            else if (count == 0)
            {
                count = 8;
            }

            var type = (opcode >> 3) & 3;
            var left = (opcode & 0x0100) != 0;
            var value = State.D[register] & M68kCpuState.Mask(size);
            WriteDataRegister(register, Shift(value, count, size, type, left), size);
            return GetRegisterShiftCycles(size, count);
        }

        /// <summary>
        /// MC68000 retirement cycles for a register shift or rotate: six cycles
        /// for byte and word forms, eight for long, plus two per shifted bit.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int GetRegisterShiftCycles(M68kOperandSize size, int count)
            => (size == M68kOperandSize.Long ? 8 : 6) + (count * 2);

        /// <summary>
        /// The cached fixed-plan-run form of <see cref="ExecutePlannedRegisterShiftWithoutCycles"/>,
        /// operating on the run's register snapshot instead of <see cref="State"/>.
        /// </summary>
        /// <returns>The retirement cycles for the instruction.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ExecuteFixedPlanRunRegisterShift(
            ref M68000FixedPlanRunRegisters registers,
            ushort opcode)
        {
            var register = opcode & 7;
            var size = ((opcode >> 6) & 3) switch
            {
                0 => M68kOperandSize.Byte,
                1 => M68kOperandSize.Word,
                _ => M68kOperandSize.Long
            };
            var count = (opcode >> 9) & 7;
            if ((opcode & 0x0020) != 0)
            {
                count = (int)(GetFixedPlanRunDataRegister(in registers, count) & 63);
            }
            else if (count == 0)
            {
                count = 8;
            }

            var mask = M68kCpuState.Mask(size);
            var shifted = M68kIntegerSemantics.Shift(
                GetFixedPlanRunDataRegister(in registers, register) & mask,
                count,
                size,
                (opcode >> 3) & 3,
                (opcode & 0x0100) != 0,
                (registers.StatusRegister & M68kCpuState.Extend) != 0);
            SetFixedPlanRunShiftFlags(
                ref registers.StatusRegister,
                shifted.Value,
                size,
                shifted.Carry,
                shifted.ExtendChanged,
                shifted.Extend,
                shifted.Overflow);
            SetFixedPlanRunSizedDataRegister(
                ref registers,
                register,
                shifted.Value & mask,
                size,
                mask);
            return GetRegisterShiftCycles(size, count);
        }

        /// <summary>
        /// The cached fixed-plan-run form of the shift/rotate condition codes.
        /// Mirrors <see cref="Shift"/>: negative and zero from the result, carry
        /// always assigned, extend only when the operation touched it, and
        /// overflow from the operation.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetFixedPlanRunShiftFlags(
            ref ushort statusRegister,
            uint value,
            M68kOperandSize size,
            bool carry,
            bool extendChanged,
            bool extend,
            bool overflow)
        {
            var status = (ushort)((statusRegister & ~M68kIntegerSemantics.LogicFlags) |
                M68kIntegerSemantics.GetNegativeZeroFlags(value, size));
            if (carry)
            {
                status |= M68kCpuState.Carry;
            }

            if (overflow)
            {
                status |= M68kCpuState.Overflow;
            }

            if (extendChanged)
            {
                status = extend
                    ? (ushort)(status | M68kCpuState.Extend)
                    : (ushort)(status & ~M68kCpuState.Extend);
            }

            statusRegister = status;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePlannedRegisterAddSubExtend(ushort opcode)
        {
            var size = ((opcode >> 6) & 7) switch
            {
                4 => M68kOperandSize.Byte,
                5 => M68kOperandSize.Word,
                _ => M68kOperandSize.Long
            };
            var destinationRegister = (opcode >> 9) & 7;
            var source = State.D[opcode & 7];
            var destination = State.D[destinationRegister];
            var result = (opcode & 0xF000) == 0xD000
                ? AddWithExtend(destination, source, size)
                : SubtractWithExtend(destination, source, size);
            WriteDataRegister(destinationRegister, result, size);
            AddInstructionCycles(size == M68kOperandSize.Long ? 8 : 4);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteDataRegisterArithmetic(
            int line,
            int opmode,
            int sourceRegister,
            int register,
            M68kOperandSize size)
        {
            var registerToEa = opmode >= 4;
            if (line == 0xB)
            {
                registerToEa = true;
            }

            var eaValue = State.D[sourceRegister] & M68kCpuState.Mask(size);
            var regValue = State.D[register] & M68kCpuState.Mask(size);
            uint result;
            switch (line)
            {
                case 0x8:
                    result = eaValue | regValue;
                    if (registerToEa)
                    {
                        WriteDataRegister(sourceRegister, result, size);
                    }
                    else
                    {
                        WriteDataRegister(register, result, size);
                    }

                    SetLogicFlags(result, size);
                    break;
                case 0x9:
                    result = Subtract(regValue, eaValue, size, setExtend: true);
                    WriteDataRegister(register, result, size);
                    break;
                case 0xB:
                    if (opmode >= 4)
                    {
                        result = eaValue ^ regValue;
                        WriteDataRegister(sourceRegister, result, size);
                        SetLogicFlags(result, size);
                    }
                    else
                    {
                        _ = Subtract(regValue, eaValue, size, setExtend: false, storeResult: false);
                    }

                    break;
                case 0xC:
                    result = eaValue & regValue;
                    if (registerToEa)
                    {
                        WriteDataRegister(sourceRegister, result, size);
                    }
                    else
                    {
                        WriteDataRegister(register, result, size);
                    }

                    SetLogicFlags(result, size);
                    break;
                default:
                    result = Add(regValue, eaValue, size, setExtend: true);
                    WriteDataRegister(register, result, size);
                    break;
            }

            var cycles = line == 0xB && opmode < 4
                ? GetCompareCycles(0, sourceRegister, size)
                : registerToEa
                    ? GetAluDataToEaCycles(0, sourceRegister, size)
                    : GetAluEaToDataCycles(0, sourceRegister, size);
            if ((line is 0x9 or 0xD) && opmode == 2 && !UsesFormatWordExceptionFrames)
            {
                CompleteM68000PrefetchWithInternalTail(cycles, 4, sampleIplBeforeFetch: true);
            }
            else
            {
                if (size != M68kOperandSize.Long)
                    SampleM68000IplAtQueuedOpcode();
                AddInstructionCycles(cycles);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ExecuteRegisterArithmeticEaToData(
            int line,
            int opmode,
            int sourceMode,
            int sourceRegister,
            int register,
            M68kOperandSize size)
        {
            var timedLongMemory = PrepareM68000LongMemoryOperand(sourceMode, sourceRegister, size);
            var timedWordSource = HasM68000WordMemoryAluTiming(sourceMode, sourceRegister, size);
            var postincrementAdd = !timedWordSource && IsM68000PostincrementAdd(line, sourceMode, size);
            if (postincrementAdd)
                SampleM68000IplAtCurrentBusPhase();
            var eaValue = ReadRegisterArithmeticSourceEa(sourceMode, sourceRegister, size, timedWordSource,
                sampleIplBetweenWords: timedLongMemory && line != 0xB);
            if (sourceMode == 7 && sourceRegister == 4)
            {
                SampleM68000IplAtQueuedOpcode();
            }
            var regValue = State.D[register] & M68kCpuState.Mask(size);
            uint result;
            switch (line)
            {
                case 0x8:
                    result = regValue | eaValue;
                    WriteDataRegister(register, result, size);
                    SetLogicFlags(result, size);
                    break;
                case 0x9:
                    result = Subtract(regValue, eaValue, size, setExtend: true);
                    WriteDataRegister(register, result, size);
                    break;
                case 0xB:
                    _ = Subtract(regValue, eaValue, size, setExtend: false, storeResult: false);
                    break;
                case 0xC:
                    result = regValue & eaValue;
                    WriteDataRegister(register, result, size);
                    SetLogicFlags(result, size);
                    break;
                default:
                    result = Add(regValue, eaValue, size, setExtend: true);
                    WriteDataRegister(register, result, size);
                    break;
            }

            if (timedWordSource)
            {
                CommitRequiredSequentialFinalPrefetch(requireTransferRetirementEdge: true);
            }
            else if (postincrementAdd ||
                (!_useM68020BriefIndexedAddressing && sourceMode == 7 && sourceRegister == 4))
            {
                CommitRequiredSequentialFinalPrefetch();
            }

            var cycles = line == 0xB && opmode < 4
                ? GetCompareCycles(sourceMode, sourceRegister, size)
                : GetAluEaToDataCycles(sourceMode, sourceRegister, size);
            if (timedLongMemory)
            {
                CompleteM68000PrefetchWithInternalTail(cycles, 2);
            }
            else if ((line is 0x9 or 0xD) && opmode == 2 && sourceMode == 1 && !UsesFormatWordExceptionFrames)
            {
                CompleteM68000PrefetchWithInternalTail(cycles, 4, sampleIplBeforeFetch: true);
            }
            else if ((line is 0x9 or 0xD) && opmode == 2 &&
                sourceMode >= 2 && (sourceMode != 7 || sourceRegister != 4))
            {
                CompleteM68000PrefetchWithInternalTail(cycles, 2);
            }
            else
            {
                AddInstructionCycles(cycles);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsM68000PostincrementAdd(int line, int mode, M68kOperandSize size)
            => line == 0xD && mode == 3 && size != M68kOperandSize.Long && !UsesFormatWordExceptionFrames;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool HasM68000WordMemoryAluTiming(int mode, int register, M68kOperandSize size)
            => size == M68kOperandSize.Word && mode >= 2 && (mode != 7 || register < 4) &&
                _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ReadRegisterArithmeticSourceEa(
            int sourceMode, int sourceRegister, M68kOperandSize size, bool sampleIplBeforeRead, bool sampleIplBetweenWords)
        {
            if (sourceMode == 1)
            {
                return State.A[sourceRegister] & M68kCpuState.Mask(size);
            }

            if (size != M68kOperandSize.Long)
            {
                AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
            }

            AddInstructionCyclesFromBase(_instructionCycleFloor, GetEaOperandCycles(sourceMode, sourceRegister, size));
            if (sourceMode == 2)
            {
                var address = State.A[sourceRegister];
                _dataAccessStackedProgramCounter = State.ProgramCounter;
                _dataReadFaultAccessKind = M68kBusAccessKind.CpuDataRead;
                if (sampleIplBeforeRead && (address & 1) == 0)
                    SampleM68000IplAtCurrentBusPhase(immediate: true);
                return ReadMemorySized(address, size, sampleIplBetweenWords);
            }

            if (sourceMode == 3)
            {
                if (sampleIplBeforeRead && (State.A[sourceRegister] & 1) == 0)
                    SampleM68000IplAtCurrentBusPhase(immediate: true);
                return ReadPostincrement(sourceRegister, size, sampleIplBetweenWords);
            }

            return ReadDisplacementMemory(sourceRegister, size, sampleIplBeforeRead, sampleIplBetweenWords);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePlannedOrLongToDataRegister(ushort opcode)
        {
            ExecuteLongLogicalOperation(opcode, M68kOpcodePlanKind.DataRegisterLongOrToRegister);
            AddInstructionCycles(8);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePlannedEorLongToDataRegister(ushort opcode)
        {
            ExecuteLongLogicalOperation(opcode, M68kOpcodePlanKind.DataRegisterLongEorToDestination);
            AddInstructionCycles(8);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePlannedAndLongToDataRegister(ushort opcode)
        {
            ExecuteLongLogicalOperation(opcode, M68kOpcodePlanKind.DataRegisterLongAndToRegister);
            AddInstructionCycles(8);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePlannedAddLongToDataRegister(ushort opcode)
            => ExecuteAddLongToDataRegister((opcode >> 9) & 7, opcode & 7);

        private void ExecuteAddLongToDataRegister(int destinationRegister, int sourceRegister)
        {
            ExecuteAddLongRegisterOperation(destinationRegister, sourceRegister);
            if (!UsesFormatWordExceptionFrames)
                CompleteM68000PrefetchWithInternalTail(8, 4, sampleIplBeforeFetch: true);
            else
                AddInstructionCycles(8);
        }

        private void ExecutePackedMoveq(in M68kPackedOpcodePlan plan)
        {
            ExecuteMoveqRegister(plan.Register, plan.Displacement);
            AddInstructionCycles(4);
        }

        private void ExecutePackedBranch(in M68kPackedOpcodePlan plan, uint instructionPc)
        {
			var branchBase = State.ProgramCounter;
			var taken = plan.Condition == 0 || CheckCondition(plan.Condition);
            var dependentWordBra = plan.ExtensionDisplacement && plan.Condition == 0 && !UsesFormatWordExceptionFrames;
            if (!dependentWordBra)
                AddPendingInternalCycles(taken ? 2 : 4);
			if (plan.Condition >= 2 && !plan.ExtensionDisplacement)
			{
				CommitStartedConditionalBranchFallthroughPrefetch();
			}
            _consumeWithoutPrefetch = taken;
            var offset = plan.ExtensionDisplacement
                ? unchecked((short)FetchWord())
                : plan.Displacement;
            _consumeWithoutPrefetch = false;
            if (dependentWordBra)
                AddPendingInternalCycles(2);
            if (taken)
            {
                var target = unchecked((uint)(branchBase + offset));
                if (_instructionFrequency.Enabled)
                {
                    _instructionFrequency.RecordTakenBranch(
                        instructionPc,
                        State.LastOpcode,
                        target,
                        plan.ExtensionDisplacement ? 4 : 2);
                }

                AddInstructionCycles(10);
                BranchToAndRefillTarget(
                    target,
                    branchBase,
                    interruptibleTargetFetch: plan.Condition != 1,
                    branchTransitionKind: plan.Condition == 0
                        ? M68kBranchInterruptTransitionKind.Unconditional
                        : M68kBranchInterruptTransitionKind.Conditional);
                return;
            }

            AddInstructionCycles(plan.ExtensionDisplacement ? 12 : 8);
            CompleteConditionalBranchFallthrough(plan.ExtensionDisplacement);
        }

        private void ExecutePackedDbcc(ushort opcode, in M68kPackedOpcodePlan plan)
        {
            if ((opcode & 0xFFF8) == 0x51C8)
            {
                ExecutePlannedDbra(opcode);
                return;
            }

            var branchBase = State.ProgramCounter;
            var conditionTrue = CheckCondition(plan.Condition);
            AddPendingInternalCycles(conditionTrue ? 4 : 2);
            _consumeWithoutPrefetch = !conditionTrue;
            var displacement = unchecked((short)FetchWord());
            _consumeWithoutPrefetch = false;
            if (!conditionTrue)
            {
                var register = plan.Register;
                var counter = (ushort)((State.D[register] & 0xFFFF) - 1);
                var target = unchecked((uint)(branchBase + displacement));
                if (counter != 0xFFFF)
                {
                    if (_instructionFrequency.Enabled)
                    {
                        _instructionFrequency.RecordTakenBranch(State.LastInstructionProgramCounter, State.LastOpcode, target, 4);
                    }

                    AddInstructionCycles(10);
                    TransitionTakenDbccTarget(target, State.ProgramCounter);
                    State.D[register] = (State.D[register] & 0xFFFF_0000) | counter;
                    return;
                }

                State.D[register] = (State.D[register] & 0xFFFF_0000) | counter;
                AddInstructionCycles(14);
                CompleteExpiredDbccRefill(target, State.ProgramCounter);
                return;
            }

            CompleteTrueDbccFallthrough();
        }

        private PlannedRetireMode ExecutePackedQuickRegister(in M68kPackedOpcodePlan plan)
        {
            return CompleteRegisterQuickArithmetic(ExecuteQuickRegisterOperation(
                plan.QuickValue,
                plan.Size,
                plan.DestinationMode,
                plan.DestinationRegister,
                plan.Variant != 0));
        }

        private void ExecutePackedMove(in M68kPackedOpcodePlan plan)
        {
            SampleMoveImmediatePostincrementIpl(
                plan.SourceMode, plan.SourceRegister, plan.DestinationMode, plan.Size);
            if ((plan.SourceMode == 3 || plan.DestinationMode == 3) &&
                TryExecuteMoveFast(
                    plan.SourceMode,
                    plan.SourceRegister,
                    plan.DestinationMode,
                    plan.DestinationRegister,
                    plan.Size))
            {
                return;
            }

            if (plan.SourceMode == 5 && plan.DestinationMode == 0)
            {
                ExecuteMoveDisplacementToData(plan.SourceRegister, plan.DestinationRegister, plan.Size);
                return;
            }

            var moveWritesMemory = plan.DestinationMode != 1 && plan.DestinationMode != 0;
            var source = ResolvePlannedEaWithoutPrefetchTopUp(
                plan.SourceMode,
                plan.SourceRegister,
                plan.Size,
                completeWordPostIncrementBeforeRead: plan.Size == M68kOperandSize.Word);
            if (plan.Size == M68kOperandSize.Word && !source.IsRegister)
            {
                AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
            }

            var refillAfterAbsoluteLongWrite = M68000MoveRefillsAfterAbsoluteLongWrite(
                plan.SourceMode, plan.SourceRegister, plan.DestinationMode, plan.DestinationRegister, plan.Size);
            var sampleIplBetweenWords =
                PrepareMoveSourceRead(plan.SourceMode, plan.SourceRegister, plan.DestinationMode, plan.Size, source.Address);
            var value = ReadPlannedEaValue(in source, sampleIplBetweenWords,
                splitLongword: plan.DestinationMode == 3 && IsTimedM68000LongMove(plan.Size));
            if (!moveWritesMemory && (sampleIplBetweenWords ||
                (IsTimedM68000LongMove(plan.Size) && plan.SourceMode == 7 && plan.SourceRegister == 4)))
            {
                SampleM68000IplAtCurrentBusPhase();
                CompleteM68000LongMoveToRegister(plan.DestinationMode, plan.DestinationRegister, value, source.EaCycles);
                return;
            }
            if (!moveWritesMemory)
            {
                PrefetchFallthroughAfterMoveSourceRead(
                    sampleIplAfterDataPhase:
                        plan.Size == M68kOperandSize.Word &&
                        plan.SourceMode == 2 &&
                        plan.DestinationMode == 0);
            }
            var updateNegativeZeroBeforeWrite =
                (plan.Size == M68kOperandSize.Word && plan.DestinationMode is 2 or 3 or 4 or 5 or 6 or 7) ||
                (plan.Size == M68kOperandSize.Long &&
                ((plan.SourceMode == 4 && plan.DestinationMode is not 2 and not 3) ||
                    (plan.SourceMode == 3 && plan.DestinationMode == 6) ||
                    plan.DestinationMode == 4 || plan.DestinationMode == 6 ||
                    (plan.SourceMode == 2 && plan.DestinationMode == 5) ||
                    (plan.SourceMode == 3 && plan.DestinationMode == 5) ||
                    (plan.SourceMode == 5 && plan.DestinationMode == 5) ||
                    (plan.SourceMode == 6 && plan.DestinationMode == 5) ||
                    (plan.SourceMode == 7 && plan.SourceRegister == 4 && plan.DestinationMode == 5) ||
                    (plan.SourceMode == 7 && plan.SourceRegister == 3 && plan.DestinationMode == 5) ||
                    (plan.SourceMode == 7 && plan.SourceRegister == 1 && plan.DestinationMode == 5) ||
                    (plan.SourceMode == 0 && plan.DestinationMode == 5) ||
                    (plan.SourceMode == 1 && plan.DestinationMode == 5) ||
                    (plan.DestinationMode == 7 && plan.DestinationRegister <= 1 &&
                        (plan.SourceMode != 3 || plan.DestinationRegister == 0))));
            var updateZeroBeforeWrite = plan.Size == M68kOperandSize.Long &&
                ((plan.SourceMode == 5 && plan.SourceRegister == 7) ||
                    (plan.SourceMode == 4 && plan.DestinationMode == 2 &&
                        !(plan.DestinationRegister <= 1 ||
                            (plan.DestinationRegister == 6 && plan.SourceRegister == 0))) ||
                    (plan.SourceMode == 7 && plan.SourceRegister == 1 && plan.DestinationMode == 2));
            var updateLowWordNegativeBeforeWrite = plan.Size == M68kOperandSize.Long &&
                ((plan.SourceMode == 6 && plan.DestinationMode is 2 or 3) ||
                    (plan.SourceMode == 2 && (plan.DestinationMode == 3 ||
                        (plan.DestinationMode == 2 && plan.DestinationRegister == 2) ||
                        (plan.SourceRegister == 7 && plan.DestinationMode == 2))) ||
                    (plan.SourceMode == 3 && (plan.DestinationMode is 2 or 3 ||
                        (plan.DestinationMode == 7 && plan.DestinationRegister == 1))) ||
                    (plan.SourceMode == 4 && plan.DestinationMode == 3) ||
                    (plan.SourceMode == 5 && plan.DestinationMode is 2 or 3) ||
                    (plan.SourceMode == 7 && plan.SourceRegister == 0 && plan.DestinationMode == 3) ||
                    (plan.SourceMode == 7 && plan.SourceRegister == 2 && plan.DestinationMode == 2 && plan.DestinationRegister == 6) ||
                    (plan.SourceMode == 7 && plan.SourceRegister == 2 && plan.DestinationMode is 3 or 5));
            var clearNegativeZeroBeforeWrite = plan.Size == M68kOperandSize.Long &&
                plan.DestinationMode == 2 &&
                ((plan.SourceMode == 4 &&
                        (plan.DestinationRegister <= 1 ||
                            (plan.DestinationRegister == 6 && plan.SourceRegister == 0))) ||
                    (plan.SourceMode == 2 && plan.SourceRegister != 7 && plan.DestinationRegister != 2) ||
                    (plan.SourceMode == 7 && plan.SourceRegister is 2 or 3 &&
                        !(plan.SourceRegister == 2 && plan.DestinationRegister == 6)));
            var preserveOverflowUntilSuccessfulWrite = plan.Size == M68kOperandSize.Long &&
                ((plan.DestinationMode == 6 && plan.SourceMode is 0 or 1) ||
                    (plan.SourceMode == 0 && plan.DestinationMode == 5) ||
                    (plan.SourceMode == 1 && plan.DestinationMode == 5) ||
                    (plan.SourceMode == 7 && plan.SourceRegister == 4 && plan.DestinationMode == 5));
            var preserveCarryUntilSuccessfulWrite = plan.Size == M68kOperandSize.Long &&
                ((plan.DestinationMode == 6 && plan.DestinationRegister != 7 && plan.SourceMode is 0 or 1) ||
                    (plan.SourceMode == 0 && plan.DestinationMode == 6) ||
                    (plan.SourceMode == 1 && plan.DestinationMode == 6) ||
                    (plan.SourceMode == 0 && plan.DestinationMode == 5) ||
                    (plan.SourceMode == 1 && plan.DestinationMode == 5));
            var deferConditionCodesUntilSuccessfulWrite = plan.Size == M68kOperandSize.Long &&
                ((plan.SourceMode == 7 && plan.SourceRegister == 4 && plan.DestinationMode is 2 or 3) ||
                    (plan.SourceMode is 0 or 1 && plan.DestinationMode is 2 or 3));
            var addressErrorStackedProgramCounterOffset = GetMoveDestinationAddressErrorStackedProgramCounterOffset(
                plan.Size,
                plan.SourceMode,
                plan.DestinationMode,
                plan.DestinationRegister);
            if (!PrepareM68000MoveDestination(plan.SourceMode, plan.DestinationMode, plan.Size) &&
                plan.Size == M68kOperandSize.Byte && plan.SourceMode == 4 && plan.DestinationMode == 4 &&
                _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames)
            {
                PrefetchFallthroughAfterMoveSourceRead();
            }

            var destination = moveWritesMemory
                ? ResolvePlannedEaWithoutPrefetchTopUp(
                    plan.DestinationMode,
                    plan.DestinationRegister,
                    plan.Size,
                    write: true,
                    addressErrorStackedProgramCounterOffset: addressErrorStackedProgramCounterOffset)
                : ResolvePlannedEa(
                    plan.DestinationMode,
                    plan.DestinationRegister,
                    plan.Size,
                    write: true,
                    addressErrorStackedProgramCounterOffset: addressErrorStackedProgramCounterOffset);
            if (plan.DestinationMode != 1)
            {
                if (!preserveOverflowUntilSuccessfulWrite && !deferConditionCodesUntilSuccessfulWrite)
                {
                    State.SetFlag(M68kCpuState.Overflow, false);
                }

                if (!deferConditionCodesUntilSuccessfulWrite)
                {
                    if (!preserveCarryUntilSuccessfulWrite)
                    {
                        State.SetFlag(M68kCpuState.Carry, false);
                    }

                    if (updateNegativeZeroBeforeWrite)
                    {
                        State.SetNegativeZero(value, plan.Size);
                    }
                    else if (updateZeroBeforeWrite)
                    {
                        State.SetFlag(M68kCpuState.Zero, (value & M68kCpuState.Mask(plan.Size)) == 0);
                    }
                    else if (updateLowWordNegativeBeforeWrite)
                    {
                        State.SetFlag(M68kCpuState.Negative, (value & 0x8000) != 0);
                        State.SetFlag(M68kCpuState.Zero, false);
                    }
                    else if (clearNegativeZeroBeforeWrite)
                    {
                        State.SetFlag(M68kCpuState.Negative, false);
                        State.SetFlag(M68kCpuState.Zero, false);
                    }
                }
            }

            if (plan.Size == M68kOperandSize.Word && plan.DestinationMode == 4)
            {
                UsePrefetchedInstructionWordForAddressErrorFrame();
            }

            if (plan.Size == M68kOperandSize.Word &&
                plan.DestinationMode != 4 &&
                !destination.IsRegister &&
                (destination.Address & 1) != 0)
            {
                AddInstructionCycles(GetMoveWordDestinationWriteFaultCycles(
                    source.EaCycles,
                    plan.DestinationMode,
                    plan.DestinationRegister));
            }
            else if (plan.Size == M68kOperandSize.Word &&
                plan.DestinationMode == 4 &&
                !destination.IsRegister &&
                (destination.Address & 1) != 0)
            {
                AddInstructionCycles(
                    EstimateMoveCycles(source.EaCycles, plan.DestinationMode, plan.DestinationRegister, plan.Size) + 4);
            }
            else if (plan.Size == M68kOperandSize.Long && !destination.IsRegister && (destination.Address & 1) != 0)
            {
                var cycles = EstimateMoveCycles(
                    source.EaCycles,
                    plan.DestinationMode,
                    plan.DestinationRegister,
                    plan.Size);
                AddInstructionCycles(GetMoveLongDestinationWriteFaultCycles(
                    cycles,
                    plan.DestinationMode,
                    plan.DestinationRegister));
            }

            if (moveWritesMemory &&
                !destination.IsRegister &&
                MoveDestinationHasExtensionWord(plan.DestinationMode, plan.DestinationRegister) &&
                !refillAfterAbsoluteLongWrite)
            {
                PrefetchNextOpcodeBeforeMoveMemoryWriteback(
                    sampleIplBeforeWrite: plan.Size == M68kOperandSize.Long && plan.SourceMode == 1 &&
                        plan.DestinationMode == 5 && (destination.Address & 1) == 0);
            }

            SampleMoveIplBeforeWriteback(plan.Size, plan.SourceMode, plan.SourceRegister,
                plan.DestinationMode, destination.Address);
            WritePlannedEaValue(in destination, value, moveIplSample:
                GetM68000LongMoveIplSample(plan.Size, plan.SourceMode, plan.SourceRegister, plan.DestinationMode, plan.DestinationRegister));
            if (refillAfterAbsoluteLongWrite)
            {
                CompleteM68000MovePrefetchAfterAbsoluteLongWrite(sampleIplAfterWriteback: plan.Size != M68kOperandSize.Long);
            }
            else if (moveWritesMemory && !destination.IsRegister)
            {
                PrefetchFallthroughAfterMemoryWriteback();
            }

            if (plan.DestinationMode != 1 && deferConditionCodesUntilSuccessfulWrite)
            {
                State.SetNegativeZero(value, plan.Size);
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
            }
            else if (plan.DestinationMode != 1 && (updateZeroBeforeWrite || updateLowWordNegativeBeforeWrite))
            {
                State.SetNegativeZero(value, plan.Size);
            }
            else if (plan.DestinationMode != 1 && !updateNegativeZeroBeforeWrite && !updateZeroBeforeWrite)
            {
                State.SetNegativeZero(value, plan.Size);
            }
            else if (plan.DestinationMode != 1 && preserveOverflowUntilSuccessfulWrite)
            {
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
            }

            AddInstructionCycles(EstimateMoveCycles(source.EaCycles, plan.DestinationMode, plan.DestinationRegister, plan.Size));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePackedMoveLongPostincrementToData(in M68kPackedOpcodePlan plan)
            => ExecuteMovePostincrementToData(plan.SourceRegister, plan.DestinationRegister, M68kOperandSize.Long);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePackedMoveLongDataToPostincrement(in M68kPackedOpcodePlan plan)
            => ExecuteMoveLongDataToPostincrement(plan.SourceRegister, plan.DestinationRegister);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteMoveLongDataToPostincrement(int sourceRegister, int destinationRegister)
        {
            var destinationAddress = State.A[destinationRegister];
            var value = State.D[sourceRegister];
            _dataAccessStackedProgramCounter = State.ProgramCounter + 2;
            if ((destinationAddress & 1) != 0)
            {
                AddInstructionCycles(8);
            }

            SampleM68000IplAtCurrentBusPhase(immediate: true);
            WriteLong(destinationAddress, value);
            SetAddressRegister(destinationRegister, unchecked(destinationAddress + 4));
            State.SetNegativeZeroLong(value);
            State.SetFlag(M68kCpuState.Overflow, false);
            State.SetFlag(M68kCpuState.Carry, false);
            if (_m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames)
            {
                // The final IRC refill follows the two writes. ROM can publish
                // its value early, but MOVE retires at the physical data phase.
                PrefetchFallthroughAfterMemoryWriteback(requireTransferRetirementEdge: true);
            }
            AddInstructionCycles(12);
        }

        private void ExecutePackedImmediate(ushort opcode, in M68kPackedOpcodePlan plan)
        {
            if ((opcode & 0xFFF8) == 0x0200)
            {
                ExecutePlannedAndiByteDataRegister(opcode);
                return;
            }

            var writesEffectiveAddress = plan.Variant != 5;
            var longImmediateRegisterArithmetic =
                plan.DestinationMode == 0 &&
                plan.Size == M68kOperandSize.Long &&
                plan.Variant is 2 or 3;
            var immediate = FetchImmediate(plan.Size, longImmediateRegisterArithmetic);
            if (plan.DestinationMode == 0 && !longImmediateRegisterArithmetic)
            {
                SampleM68000IplAtQueuedOpcode();
            }
            AddInstructionCycles(GetImmediateFetchCycles(plan.Size));
            var timedLongMemory = PrepareM68000LongMemoryOperand(plan.DestinationMode, plan.DestinationRegister, plan.Size);
            var longPredecrement = writesEffectiveAddress && plan.Size == M68kOperandSize.Long && plan.DestinationMode == 4;
            var addressErrorStackedProgramCounterOffset = writesEffectiveAddress && plan.Size == M68kOperandSize.Long &&
                plan.DestinationMode is 4 or 5 or 6 ? -2 : 0;
            var destinationEa = ResolvePlannedEa(
                plan.DestinationMode,
                plan.DestinationRegister,
                plan.Size,
                write: writesEffectiveAddress,
                addressErrorStackedProgramCounterOffset: addressErrorStackedProgramCounterOffset);
            if (longPredecrement)
            {
                SetAddressRegister(plan.DestinationRegister, destinationEa.Address);
            }
            if (plan.Size != M68kOperandSize.Long && !destinationEa.IsRegister)
            {
                AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
            }

            var destination = ReadPlannedEaValue(in destinationEa, timedLongMemory);
            if (writesEffectiveAddress && !destinationEa.IsRegister)
            {
                PrefetchFallthroughBeforeMemoryWriteback();
            }

            switch (plan.Variant)
            {
                case 0:
                    destination |= immediate;
                    WritePlannedEaValue(in destinationEa, destination, readModifyWrite: true);
                    SetLogicFlags(destination, plan.Size);
                    break;
                case 1:
                    destination &= immediate;
                    WritePlannedEaValue(in destinationEa, destination, readModifyWrite: true);
                    SetLogicFlags(destination, plan.Size);
                    break;
                case 2:
                    destination = Subtract(destination, immediate, plan.Size, setExtend: true);
                    WritePlannedEaValue(in destinationEa, destination, readModifyWrite: true);
                    break;
                case 3:
                    destination = Add(destination, immediate, plan.Size, setExtend: true);
                    WritePlannedEaValue(in destinationEa, destination, readModifyWrite: true);
                    break;
                case 4:
                    destination ^= immediate;
                    WritePlannedEaValue(in destinationEa, destination, readModifyWrite: true);
                    SetLogicFlags(destination, plan.Size);
                    break;
                default:
                    _ = Subtract(destination, immediate, plan.Size, setExtend: false, storeResult: false);
                    break;
            }

            var nominalCycles = writesEffectiveAddress
                ? GetImmediateAluCycles(plan.DestinationMode, plan.DestinationRegister, plan.Size)
                : GetCmpiCycles(plan.Size, plan.DestinationMode, plan.DestinationRegister);
            if (plan.DestinationMode == 0 && plan.Size == M68kOperandSize.Long && _m68000BusCycleTiming is not null)
            {
                CompleteM68000PrefetchWithInternalTail(nominalCycles, writesEffectiveAddress ? 4 : 2);
                return;
            }

            if (!_useM68020BriefIndexedAddressing && (plan.DestinationMode == 0 || !writesEffectiveAddress))
            {
                CommitRequiredSequentialFinalPrefetch();
            }

            AddInstructionCycles(nominalCycles);
        }

        private void ExecutePackedImmediateBtst(ushort opcode, in M68kPackedOpcodePlan plan)
        {
            if ((opcode & 0xFFF8) == 0x0810)
            {
                ExecutePlannedBtstImmediateAddressIndirect(opcode);
                return;
            }

            if (plan.DestinationMode == 0)
            {
                ExecuteM68000ImmediateRegisterBtst(plan.DestinationRegister);
                return;
            }

            var bit = FetchWord() & 31;
            ChargeM68000IndexedBtstAddressCycles(plan.DestinationMode, plan.DestinationRegister);
            var bitEa = ResolvePlannedEa(plan.DestinationMode, plan.DestinationRegister, plan.Size);
            SampleM68000IplAtCurrentBusPhase(immediate: !UsesFormatWordExceptionFrames);
            var value = ReadPlannedEaValue(in bitEa);
            var maskedBit = bit & 7;
            State.SetFlag(M68kCpuState.Zero, (value & (1u << (int)maskedBit)) == 0);
            if (!_useM68020BriefIndexedAddressing)
                CommitRequiredSequentialFinalPrefetch();
            AddInstructionCycles(GetImmediateBtstCycles(plan.DestinationMode, plan.DestinationRegister));
        }

        private void ExecutePackedRegisterArithmetic(in M68kPackedOpcodePlan plan)
        {
            var line = plan.Variant >> 4;
            var opmode = plan.Variant & 7;
            if (plan.SourceMode != 0)
            {
                ExecuteRegisterArithmeticEaToData(
                    line,
                    opmode,
                    plan.SourceMode,
                    plan.SourceRegister,
                    plan.Register,
                    plan.Size);
                return;
            }

            ExecuteDataRegisterArithmetic(line, opmode, plan.SourceRegister, plan.Register, plan.Size);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePackedOrLongToDataRegister(in M68kPackedOpcodePlan plan)
        {
            ExecutePackedLongLogicalOperation(in plan, plan.Kind);
            AddInstructionCycles(8);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePackedEorLongToDataRegister(in M68kPackedOpcodePlan plan)
        {
            ExecutePackedLongLogicalOperation(in plan, plan.Kind);
            AddInstructionCycles(8);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePackedAndLongToDataRegister(in M68kPackedOpcodePlan plan)
        {
            ExecutePackedLongLogicalOperation(in plan, plan.Kind);
            AddInstructionCycles(8);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecutePackedAddLongToDataRegister(in M68kPackedOpcodePlan plan)
            => ExecuteAddLongToDataRegister(plan.Register, plan.SourceRegister);

        private static M68kOperandSize DecodeQuickSize(ushort opcode)
            => ((opcode >> 6) & 3) switch
            {
                0 => M68kOperandSize.Byte,
                1 => M68kOperandSize.Word,
                _ => M68kOperandSize.Long
            };

        private static M68kOperandSize DecodePlannedMoveSize(ushort opcode)
            => (opcode >> 12) switch
            {
                1 => M68kOperandSize.Byte,
                2 => M68kOperandSize.Long,
                _ => M68kOperandSize.Word
            };

        private static M68kOperandSize DecodePlannedRegisterArithmeticSize(int opmode)
            => opmode switch
            {
                0 or 4 => M68kOperandSize.Byte,
                1 or 5 => M68kOperandSize.Word,
                _ => M68kOperandSize.Long
            };

        private PlannedEaOperand ResolvePlannedEa(
            int mode,
            int register,
            M68kOperandSize size,
            bool write = false,
            bool completeWordPostIncrementBeforeRead = false,
            int addressErrorStackedProgramCounterOffset = 0)
        {
            switch (mode)
            {
                case 0:
                    return PlannedEaOperand.DataRegister(register, size);
                case 1:
                    return PlannedEaOperand.AddressRegister(register, size);
                case 2:
                    return PlannedEaOperand.Memory(
                        State.A[register],
                        size,
                        GetEaOperandCycles(mode, register, size),
                        unchecked((uint)(State.ProgramCounter + addressErrorStackedProgramCounterOffset)));
                case 3:
                {
                    var address = State.A[register];
                    return PlannedEaOperand.Memory(
                        address,
                        size,
                        GetEaOperandCycles(mode, register, size),
                        unchecked((uint)(State.ProgramCounter + addressErrorStackedProgramCounterOffset)),
                        register,
                        AddressIncrement(register, size),
                        completePostIncrementOnRead: !write,
                        completePostIncrementBeforeRead: completeWordPostIncrementBeforeRead && size == M68kOperandSize.Word);
                }
                case 4:
                {
                    var predecrementAddress = State.A[register] - AddressIncrement(register, size);
                    if (!(write && size == M68kOperandSize.Long))
                    {
                        SetAddressRegister(register, predecrementAddress);
                    }

                    return PlannedEaOperand.Memory(
                        predecrementAddress,
                        size,
                        GetEaOperandCycles(mode, register, size),
                        unchecked((uint)(GetPredecrementStackedProgramCounter(size) +
                            (write && size == M68kOperandSize.Long ? 2u : 0u) +
                            addressErrorStackedProgramCounterOffset)),
                        descendingLongWrite: true,
                        delayedPredecrementRegister: write && size == M68kOperandSize.Long ? register : -1,
                        delayedPredecrementValue: predecrementAddress);
                }
                case 5:
                {
                    var extensionAddress = State.ProgramCounter;
                    var displacement = unchecked((short)FetchWord());
                    return PlannedEaOperand.Memory(
                        unchecked((uint)(State.A[register] + displacement)),
                        size,
                        GetEaOperandCycles(mode, register, size),
                        unchecked((uint)(extensionAddress +
                            (write && size == M68kOperandSize.Long ? 2u : 0u) +
                            addressErrorStackedProgramCounterOffset)));
                }
                case 6:
                {
                    var extensionAddress = State.ProgramCounter;
                    var extension = FetchWord();
                    return PlannedEaOperand.Memory(
                        CalculateBriefIndexedAddress(State.A[register], extension),
                        size,
                        GetEaOperandCycles(mode, register, size),
                        unchecked((uint)(extensionAddress +
                            (write && size == M68kOperandSize.Long ? 2u : 0u) +
                            addressErrorStackedProgramCounterOffset)));
                }
                case 7:
                    return ResolvePlannedMode7(register, size, write, addressErrorStackedProgramCounterOffset);
                default:
                    throw new InvalidOperationException("Invalid planned effective address mode.");
            }
        }

        private PlannedEaOperand ResolvePlannedEaWithoutPrefetchTopUp(
            int mode,
            int register,
            M68kOperandSize size,
            bool write = false,
            bool completeWordPostIncrementBeforeRead = false,
            int addressErrorStackedProgramCounterOffset = 0)
        {
            var previous = _consumeWithoutPrefetch;
            _consumeWithoutPrefetch = true;
            try
            {
                return ResolvePlannedEa(
                    mode,
                    register,
                    size,
                    write,
                    completeWordPostIncrementBeforeRead,
                    addressErrorStackedProgramCounterOffset);
            }
            finally
            {
                _consumeWithoutPrefetch = previous;
            }
        }

        private PlannedEaOperand ResolvePlannedMode7(
            int register,
            M68kOperandSize size,
            bool write = false,
            int addressErrorStackedProgramCounterOffset = 0)
        {
            switch (register)
            {
                case 0:
                    return PlannedEaOperand.Memory(unchecked((uint)(short)FetchWord()), size, GetEaOperandCycles(7, register, size), State.ProgramCounter);
                case 1:
                {
                    var extensionAddress = State.ProgramCounter;
                    var address = FetchLong();
                    return PlannedEaOperand.Memory(
                        address,
                        size,
                        GetEaOperandCycles(7, register, size),
                        unchecked((uint)(State.ProgramCounter + addressErrorStackedProgramCounterOffset)));
                }
                case 2:
                {
                    var extensionAddress = State.ProgramCounter;
                    var displacement = unchecked((short)FetchWord());
                    return PlannedEaOperand.Memory(
                        unchecked((uint)(extensionAddress + displacement)),
                        size,
                        GetEaOperandCycles(7, register, size),
                        extensionAddress,
                        readFaultAccessKind: M68kBusAccessKind.CpuInstructionFetch);
                }
                case 3:
                {
                    var extensionAddress = State.ProgramCounter;
                    var extension = FetchWord();
                    return PlannedEaOperand.Memory(
                        CalculateBriefIndexedAddress(extensionAddress, extension),
                        size,
                        GetEaOperandCycles(7, register, size),
                        extensionAddress,
                        readFaultAccessKind: M68kBusAccessKind.CpuInstructionFetch);
                }
                case 4:
                    return PlannedEaOperand.ImmediateValue(FetchImmediate(size), size);
                default:
                    return RaisePlannedIllegalInstruction();
            }
        }

        private PlannedEaOperand RaisePlannedIllegalInstruction()
        {
            RaiseException(4, State.LastInstructionProgramCounter, 34);
            throw M68kIllegalInstructionException.Instance;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ReadPlannedEaValue(in PlannedEaOperand operand,
            bool sampleIplBetweenWords = false, bool splitLongword = false)
        {
            return operand.Kind switch
            {
                0 => State.D[operand.Register] & M68kCpuState.Mask(operand.Size),
                1 => operand.Size == M68kOperandSize.Word ? State.A[operand.Register] & 0xFFFF : State.A[operand.Register],
                2 => ReadPlannedMemoryEaValue(in operand, sampleIplBetweenWords, splitLongword),
                3 => operand.Immediate & M68kCpuState.Mask(operand.Size),
                _ => 0
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ReadPlannedMemoryEaValue(in PlannedEaOperand operand,
            bool sampleIplBetweenWords = false, bool splitLongword = false)
        {
            _dataAccessStackedProgramCounter = operand.AddressErrorStackedProgramCounter;
            _dataReadFaultAccessKind = operand.ReadFaultAccessKind;
            if (operand.EaCycles > 0)
            {
                AddInstructionCyclesFromBase(_instructionCycleFloor, operand.EaCycles);
            }

            if (operand.CompletePostIncrementBeforeRead)
            {
                CompletePlannedMemoryEaAccess(in operand);
            }

            var value = operand.Size switch
            {
                M68kOperandSize.Byte => ReadByte(operand.Address),
                M68kOperandSize.Word => ReadWord(operand.Address),
                _ when sampleIplBetweenWords => ReadLongWithIplSampleBetweenWords(operand.Address, immediateIpl: true),
                _ => ReadLong(operand.Address, splitLongword)
            };
            if (operand.CompletePostIncrementOnRead && !operand.CompletePostIncrementBeforeRead)
            {
                CompletePlannedMemoryEaAccess(in operand);
            }

            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WritePlannedEaValue(in PlannedEaOperand operand, uint value,
            bool readModifyWrite = false, M68000LongMoveIplSample moveIplSample = M68000LongMoveIplSample.None)
        {
            value &= M68kCpuState.Mask(operand.Size);
            switch (operand.Kind)
            {
                case 0:
                    WriteDataRegister(operand.Register, value, operand.Size);
                    return;
                case 1:
                    SetAddressRegister(
                        operand.Register,
                        operand.Size == M68kOperandSize.Word
                            ? M68kCpuState.SignExtend(value, M68kOperandSize.Word)
                            : value);
                    return;
                case 2:
                    _dataAccessStackedProgramCounter = operand.AddressErrorStackedProgramCounter;
                    if (operand.EaCycles > 0)
                    {
                        AddInstructionCycles(operand.EaCycles);
                    }

                    if (operand.Size == M68kOperandSize.Byte)
                    {
                        WriteByte(operand.Address, (byte)value);
                    }
                    else if (operand.Size == M68kOperandSize.Word)
                    {
                        WriteWord(operand.Address, (ushort)value);
                    }
                    else
                    {
                        if (readModifyWrite ? !_useM68020BriefIndexedAddressing : operand.DescendingLongWrite)
                        {
                            WriteLongDescending(operand.Address, value);
                        }
                        else
                        {
                            WriteLong(operand.Address, value, moveIplSample);
                        }
                    }

                    if (!operand.CompletePostIncrementBeforeRead)
                    {
                        CompletePlannedMemoryEaAccess(in operand);
                    }

                    if (operand.DelayedPredecrementRegister >= 0)
                    {
                        SetAddressRegister(operand.DelayedPredecrementRegister, operand.DelayedPredecrementValue);
                    }

                    return;
                default:
                    throw new M68kEmulationException("Cannot write to an immediate MC68000 operand.");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CompletePlannedMemoryEaAccess(in PlannedEaOperand operand)
        {
            if (operand.PostIncrementRegister >= 0)
            {
                SetAddressRegister(
                    operand.PostIncrementRegister,
                    State.A[operand.PostIncrementRegister] + operand.PostIncrement);
            }
        }

        private static int EstimateMoveCycles(int sourceEaCycles, int destinationMode, int destinationRegister, M68kOperandSize size)
        {
            if (destinationMode is 0 or 1)
            {
                return 4 + sourceEaCycles;
            }

            var baseCycles = size == M68kOperandSize.Long ? 8 : 4;
            return baseCycles + sourceEaCycles + GetMoveDestinationEaCycles(destinationMode, destinationRegister);
        }

        private static int GetMoveDestinationEaCycles(int mode, int reg)
            => mode switch
            {
                2 or 3 or 4 => 4,
                5 => 8,
                6 => 10,
                7 => reg switch
                {
                    0 => 8,
                    1 => 12,
                    _ => throw new InvalidOperationException("Invalid MOVE destination effective-address timing mode.")
                },
                _ => throw new InvalidOperationException("Invalid MOVE destination effective-address timing mode.")
            };

        private static int GetMoveWordDestinationWriteFaultCycles(int sourceEaCycles, int destinationMode, int destinationRegister)
        {
            if (destinationMode == 7 && destinationRegister == 1)
            {
                return Math.Max(16, sourceEaCycles + 12);
            }

            return EstimateMoveCycles(sourceEaCycles, destinationMode, destinationRegister, M68kOperandSize.Word);
        }

        private static int GetMoveLongDestinationWriteFaultCycles(int successfulCycles, int destinationMode, int destinationRegister)
        {
            if (destinationMode == 4)
            {
                return successfulCycles;
            }

            if (destinationMode == 7 && destinationRegister == 1)
            {
                return Math.Max(16, successfulCycles - 8);
            }

            return successfulCycles - 4;
        }

        private static int GetMoveFromSrCycles(int mode, int reg)
            => mode switch
            {
                0 => 6,
                2 or 3 => 12,
                4 => 14,
                5 => 16,
                6 => 18,
                7 => reg switch
                {
                    0 => 16,
                    1 => 20,
                    _ => throw new InvalidOperationException("Invalid MOVE from SR destination timing mode.")
                },
                _ => throw new InvalidOperationException("Invalid MOVE from SR destination timing mode.")
            };

        private static int GetMoveFromSrWriteFaultCycles(int mode, int reg)
            => mode switch
            {
                2 => 8,
                4 => 10,
                3 => 8,
                5 => 12,
                6 => 14,
                7 => reg switch
                {
                    0 => 12,
                    1 => 16,
                    _ => throw new InvalidOperationException("Invalid MOVE from SR destination timing mode.")
                },
                _ => throw new InvalidOperationException("Invalid MOVE from SR destination timing mode.")
            };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RecordPlannedScalarFallback()
        {
            if (_plannedInterpreterCountersEnabled)
            {
                _plannedScalarFallbackInstructions++;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RecordPlannedFast(M68kOpcodePlanKind kind)
        {
            if (!_plannedInterpreterCountersEnabled)
            {
                return;
            }

            _plannedFastInstructions++;
            switch (kind)
            {
                case M68kOpcodePlanKind.Nop:
                    _plannedNopInstructions++;
                    break;
                case M68kOpcodePlanKind.Moveq:
                    _plannedMoveqInstructions++;
                    break;
                case M68kOpcodePlanKind.Branch:
                case M68kOpcodePlanKind.ShortUnconditionalBranch:
                    _plannedBranchInstructions++;
                    break;
                case M68kOpcodePlanKind.Dbcc:
                    _plannedDbccInstructions++;
                    break;
                case M68kOpcodePlanKind.QuickRegister:
                case M68kOpcodePlanKind.QuickLongDataRegister:
                    _plannedQuickRegisterInstructions++;
                    break;
                case M68kOpcodePlanKind.Move:
                case M68kOpcodePlanKind.MoveLongPostincrementToData:
                case M68kOpcodePlanKind.MoveLongDataToPostincrement:
                case M68kOpcodePlanKind.MoveLongDataToAbsoluteLong:
                    _plannedMoveInstructions++;
                    break;
                case M68kOpcodePlanKind.Immediate:
                    _plannedImmediateInstructions++;
                    break;
                case M68kOpcodePlanKind.ImmediateBtst:
                    _plannedImmediateBtstInstructions++;
                    break;
                case M68kOpcodePlanKind.RegisterArithmetic:
                case M68kOpcodePlanKind.DataRegisterLongOrToRegister:
                case M68kOpcodePlanKind.DataRegisterLongEorToDestination:
                case M68kOpcodePlanKind.DataRegisterLongAndToRegister:
                case M68kOpcodePlanKind.DataRegisterLongAddToRegister:
                    _plannedRegisterArithmeticInstructions++;
                    break;
            }
        }

        private bool DecodeByOpcodeLine(ushort opcode, uint instructionPc)
        {
            return (opcode >> 12) switch
            {
                0x0 => DecodeLine0(opcode, instructionPc),
                0x1 or 0x2 or 0x3 => DecodeMove(opcode, instructionPc),
                0x4 => DecodeLine4(opcode, instructionPc),
                0x5 => DecodeLine5(opcode),
                0x6 => DecodeBranch(opcode, instructionPc),
                0x7 => DecodeMoveq(opcode),
                0x8 or 0x9 or 0xB or 0xC or 0xD => DecodeArithmetic(opcode),
                0xE => DecodeShiftRotate(opcode),
                _ => false
            };
        }

        protected bool TryExecuteM68010StatusAndReturn(ushort opcode, uint instructionPc)
        {
            if (opcode == 0x4E74)
            {
                var displacement = unchecked((short)FetchWord());
                State.ProgramCounter = PullLong();
                State.SetActiveStackPointer(unchecked(State.A[7] + (uint)displacement));
                AddInstructionCycles(16);
                return true;
            }
            if ((opcode & 0xFFC0) == 0x40C0)
            {
                // An illegal operand never becomes a privileged instruction.
                // Validate the 010 destination before testing supervisor state.
                if (!IsDataAlterableEffectiveAddress((opcode >> 3) & 7, opcode & 7))
                {
                    RaiseException(4, instructionPc, 34);
                    return true;
                }
                if (!State.GetFlag(M68kCpuState.Supervisor))
                {
                    RaiseException(8, instructionPc, 34);
                    return true;
                }
            }
            if ((opcode & 0xFFC0) != 0x42C0) return false;
            var mode = (opcode >> 3) & 7;
            var reg = opcode & 7;
            if (!IsDataAlterableEffectiveAddress(mode, reg))
            {
                RaiseException(4, instructionPc, 34);
                return true;
            }
            var ea = ResolveEa(mode, reg, M68kOperandSize.Word, write: true);
            ea.Write((uint)(State.StatusRegister & 0x001F));
            AddInstructionCycles(GetMoveFromSrCycles(mode, reg));
            return true;
        }

        protected virtual bool TryExecuteModelSpecificLine4(ushort opcode, uint instructionPc)
        {
            _ = opcode;
            _ = instructionPc;
            return false;
        }

        protected virtual uint GetExceptionVectorAddress(int vector)
            => unchecked((uint)(vector * 4));

        protected virtual uint GetInterruptVectorAddress(uint vectorAddress)
            => vectorAddress;

        protected virtual ushort? GetInterruptFrameFormatWord(uint vectorAddress)
        {
            _ = vectorAddress;
            return null;
        }

        protected virtual bool UsesFormatWordExceptionFrames => _useM68020BriefIndexedAddressing;
        protected virtual bool Has68010SystemInstructions => _useM68020BriefIndexedAddressing;

        protected virtual bool IsSupportedRteFrameFormat(ushort format)
        {
            _ = format;
            return true;
        }

        protected virtual bool TryResumeRteFrame(ushort format, uint framePointer, ushort statusRegister, uint programCounter) => false;

        private bool _m68010LongMovePending;
        private ushort _m68010LongMovePhase;
        private uint _m68010LongMoveValue, _m68010LongMoveAddress;

        private void PrepareM68010LongMoveFault(uint address, uint value, ushort phase)
        {
            if (!UsesFormatWordExceptionFrames || _useM68020BriefIndexedAddressing ||
                !M68010LongMoveResumeFrame.IsOpcodeSupported(State.LastOpcode, phase >= 2)) return;
            _m68010LongMovePending = true; _m68010LongMovePhase = phase;
            _m68010LongMoveValue = value; _m68010LongMoveAddress = address;
        }

        protected ushort[]? CaptureM68010LongMoveResumeFrame(bool isWrite, M68kBusAccessKind accessKind, bool dataOperand)
        {
            if (!_m68010LongMovePending || (isWrite != (_m68010LongMovePhase >= 2)) ||
                !M68010LongMoveResumeFrame.IsOpcodeSupported(State.LastOpcode, isWrite) ||
                (accessKind == M68kBusAccessKind.CpuInstructionFetch && !dataOperand)) return null;
            var words = new ushort[16]; words[1] = M68010LongMoveResumeFrame.Marker;
            words[2] = State.LastOpcode; words[3] = (ushort)(isWrite ? 1 : 0);
            M68010WordMoveResumeFrame.Long(words, 4, State.ProgramCounter);
            M68010WordMoveResumeFrame.Long(words, 6, _prefetchAddress);
            words[8] = _prefetchWord0; words[9] = _prefetchWord1; words[10] = (ushort)_prefetchCount;
            words[11] = _m68010LongMovePhase;
            M68010WordMoveResumeFrame.Long(words, 12, _m68010LongMoveValue);
            M68010WordMoveResumeFrame.Long(words, 14, _m68010LongMoveAddress);
            return words;
        }

        // Resume pending word cycles from the frame. No decoder replay, source
        // re-read or repeated EA side effects; successful long paths stay intact.
        protected void ResumeM68010LongMove(ushort[] words, uint instructionPc, uint faultAddress,
            ushort specialStatus, ushort dataOutput, ushort dataInput, ushort instructionInput)
        {
            var opcode = words[2];
            State.LastOpcode = opcode; State.LastInstructionProgramCounter = instructionPc;
            _activeInstructionProgramCounter = instructionPc;
            State.ProgramCounter = M68010WordMoveResumeFrame.Long(words, 4);
            FlushPrefetch();
            _prefetchAddress = M68010WordMoveResumeFrame.Long(words, 6);
            _prefetchWord0 = words[8]; _prefetchWord1 = words[9]; _prefetchCount = words[10];
            _prefetchCompletedCycle0 = _prefetchCompletedCycle1 = State.Cycles;
            _instructionTracePending = State.GetFlag(M68kCpuState.Trace);
            _dataAccessStackedProgramCounter = instructionPc;
            _dataReadFaultAccessKind = (specialStatus & 0x2000) != 0 ? M68kBusAccessKind.CpuInstructionFetch : M68kBusAccessKind.CpuDataRead;
            _m68010LongMovePending = true; _m68010LongMovePhase = words[11];
            _m68010LongMoveValue = M68010WordMoveResumeFrame.Long(words, 12);
            _m68010LongMoveAddress = M68010WordMoveResumeFrame.Long(words, 14);
            var softwareCompleted = (specialStatus & 0x8000) != 0;
            var destinationMode = (opcode >> 6) & 7; var destinationRegister = (opcode >> 9) & 7;
            if (_m68010LongMovePhase >= 2)
            {
                if (!softwareCompleted) WriteWord(faultAddress, dataOutput);
                if (_m68010LongMovePhase is 2 or 4)
                {
                    var descending = _m68010LongMovePhase == 4;
                    _m68010LongMovePhase++;
                    WriteWord(descending ? _m68010LongMoveAddress : unchecked(_m68010LongMoveAddress + 2),
                        (ushort)(descending ? _m68010LongMoveValue >> 16 : _m68010LongMoveValue));
                }
                _m68010LongMovePending = false;
                if (destinationMode == 3) SetAddressRegister(destinationRegister, State.A[destinationRegister] + 4);
                if (destinationMode == 4) SetAddressRegister(destinationRegister, _m68010LongMoveAddress);
                SetLogicFlags(_m68010LongMoveValue, M68kOperandSize.Long);
                PrefetchFallthroughAfterMemoryWriteback();
                return;
            }

            var pending = softwareCompleted ? (specialStatus & 0x1000) != 0 ? dataInput : instructionInput : ReadWord(faultAddress);
            if (_m68010LongMovePhase == 0)
            {
                _m68010LongMoveValue = (uint)pending << 16;
                _m68010LongMovePhase = 1;
                pending = ReadWord(unchecked(_m68010LongMoveAddress + 2));
            }
            var value = _m68010LongMoveValue | pending;
            _m68010LongMovePending = false;
            if (((opcode >> 3) & 7) == 3) SetAddressRegister(opcode & 7, State.A[opcode & 7] + 4);
            var memoryDestination = destinationMode >= 2;
            if (!memoryDestination || destinationMode == 4) PrefetchFallthroughAfterMoveSourceRead();
            var destination = ResolvePlannedEaWithoutPrefetchTopUp(destinationMode, destinationRegister, M68kOperandSize.Long, write: true);
            if (destinationMode != 1) SetLogicFlags(value, M68kOperandSize.Long);
            if (memoryDestination && MoveDestinationHasExtensionWord(destinationMode, destinationRegister)) PrefetchNextOpcodeBeforeMoveMemoryWriteback();
            WritePlannedEaValue(in destination, value);
            if (memoryDestination && destinationMode != 4) PrefetchFallthroughAfterMemoryWriteback();
        }

        protected ushort[]? CaptureM68010WordMoveResumeFrame(bool isWrite, M68kBusAccessKind accessKind, bool dataOperand)
        {
            if (!M68010WordMoveResumeFrame.IsOpcodeSupported(State.LastOpcode, isWrite) ||
                (accessKind == M68kBusAccessKind.CpuInstructionFetch && !dataOperand)) return null;
            var words = new ushort[16];
            words[1] = M68010WordMoveResumeFrame.Marker;
            words[2] = State.LastOpcode; words[3] = (ushort)(isWrite ? 1 : 0);
            M68010WordMoveResumeFrame.Long(words, 4, State.ProgramCounter);
            M68010WordMoveResumeFrame.Long(words, 6, _prefetchAddress);
            words[8] = _prefetchWord0; words[9] = _prefetchWord1; words[10] = (ushort)_prefetchCount;
            return words;
        }

        // Continue at the suspended word bus transfer, never at the instruction
        // decoder. Source EA side effects and completed source reads stay committed.
        protected void ResumeM68010WordMove(ushort[] words, uint instructionPc, uint faultAddress,
            ushort specialStatus, ushort dataOutput, ushort dataInput, ushort instructionInput)
        {
            var opcode = words[2]; var writing = words[3] != 0;
            State.LastOpcode = opcode; State.LastInstructionProgramCounter = instructionPc;
            _activeInstructionProgramCounter = instructionPc;
            State.ProgramCounter = M68010WordMoveResumeFrame.Long(words, 4);
            FlushPrefetch();
            _prefetchAddress = M68010WordMoveResumeFrame.Long(words, 6);
            _prefetchWord0 = words[8]; _prefetchWord1 = words[9]; _prefetchCount = words[10];
            _prefetchCompletedCycle0 = _prefetchCompletedCycle1 = State.Cycles;
            _instructionTracePending = State.GetFlag(M68kCpuState.Trace);
            var softwareCompleted = (specialStatus & 0x8000) != 0;
            var destinationMode = (opcode >> 6) & 7; var destinationRegister = (opcode >> 9) & 7;
            _dataAccessStackedProgramCounter = instructionPc;
            if (writing)
            {
                if (!softwareCompleted) WriteWord(faultAddress, dataOutput);
                if (destinationMode == 3) SetAddressRegister(destinationRegister, State.A[destinationRegister] + 2);
                PrefetchFallthroughAfterMemoryWriteback();
                return;
            }

            _dataReadFaultAccessKind = (specialStatus & 0x2000) != 0 ? M68kBusAccessKind.CpuInstructionFetch : M68kBusAccessKind.CpuDataRead;
            var value = softwareCompleted ? (specialStatus & 0x1000) != 0 ? dataInput : instructionInput : ReadWord(faultAddress);
            var memoryDestination = destinationMode >= 2;
            if (!memoryDestination || destinationMode == 4) PrefetchFallthroughAfterMoveSourceRead();
            var destination = ResolvePlannedEaWithoutPrefetchTopUp(destinationMode, destinationRegister, M68kOperandSize.Word, write: true);
            if (destinationMode != 1) SetLogicFlags(value, M68kOperandSize.Word);
            if (memoryDestination && MoveDestinationHasExtensionWord(destinationMode, destinationRegister)) PrefetchNextOpcodeBeforeMoveMemoryWriteback();
            WritePlannedEaValue(in destination, value);
            if (memoryDestination && destinationMode != 4) PrefetchFallthroughAfterMemoryWriteback();
        }

        protected virtual bool ValidateRteFrame(ushort format, uint framePointer) => true;

        protected virtual bool TryHandleModelSpecificAddressError(
            uint faultAddress,
            bool isWrite,
            M68kBusAccessKind accessKind,
            bool useDataAccessStackedProgramCounter,
            ushort dataOutput)
        {
            _ = dataOutput;
            _ = faultAddress;
            _ = isWrite;
            _ = accessKind;
            _ = useDataAccessStackedProgramCounter;
            return false;
        }

        protected virtual bool TryHandleModelSpecificExceptionFrame(
            int vector,
            uint stackedProgramCounter,
            ushort savedStatusRegister)
        {
            if (!_useM68020BriefIndexedAddressing) return false;
            if (vector is 5 or 6 or 7 or 9) PushLong(State.LastInstructionProgramCounter);
            PushWord((ushort)((vector is 5 or 6 or 7 or 9 ? 0x2000 : 0) | ((vector * 4) & 0x0fff)));
            PushLong(stackedProgramCounter);
            PushWord(savedStatusRegister);
            return true;
        }

        public void Reset(uint programCounter, uint stackPointer)
        {
            FlushDeferredCpuTimingBoundary();
            _processingM68000FamilyAddressError = false;
            _addressErrorDoubleFaultHalted = false;
            Array.Clear(State.D);
            Array.Clear(State.A);
            State.ProgramCounter = programCounter;
            FlushPrefetch();
            State.ResetStackPointers(stackPointer, 0, supervisorMode: true);
            State.StatusRegister = M68kCpuState.ResetStatusRegister;
            State.VectorBaseRegister = 0;
            State.Cycles = 0;
            ResetPrefetchPipeline();
            State.Halted = false;
            State.Stopped = false;
            _stoppedInterruptResumeCycles = 0;
            State.LastOpcode = 0;
            State.LastInstructionProgramCounter = 0;
            State.RecordException(-1, 0, 0);
            _instructionTracePending = false;
            _instructionInterruptSampleCycle = long.MinValue;
            _lastInterruptSampleCycle = long.MinValue;
            RegisterDeferredInterruptSamples();
            _iplPipelineState = M68000IplPipelineState.Reset;
        }

        public void SwitchTaskContext(M68kCpuState next)
        {
            ArgumentNullException.ThrowIfNull(next);
            if (_addressErrorDoubleFaultHalted) return;
            FlushDeferredCpuTimingBoundary();
            State.CopyTaskContextFrom(next);
            FlushPrefetch();
        }

        long IM68000InterruptRecognition.LastInterruptSampleCycle => _lastInterruptSampleCycle;

        bool IM68000InterruptRecognition.HasRecognizedInterrupt(
            int pinLevel,
            long pinChangeCycle,
            int interruptMask)
        {
            if (State.Stopped)
            {
                _stoppedInterruptResumeCycles = 0;
                if (pinLevel <= (interruptMask & 7))
                {
                    return false;
                }

                if (_useM68020BriefIndexedAddressing || State.LastOpcode != 0x4E72)
                {
                    return true;
                }

                // STOP polls on the four-clock phase established by the
                // instruction. Finish the sampling interval before entry.
                const int pollClocks = 4;
                var firstPoll = _cpuRetireBusCycle - pollClocks;
                var ready = Math.Max(firstPoll, pinChangeCycle + pollClocks);
                var poll = firstPoll + ((ready - firstPoll + pollClocks - 1) & ~(pollClocks - 1L));
                if (State.Cycles < poll)
                {
                    return false;
                }

                // The retired STOP already paid for its first poll. A later
                // poll captures the interrupt before its final four clocks.
                _stoppedInterruptResumeCycles = poll == firstPoll ? 0 : pollClocks;
                return true;
            }

            if (_lastInterruptSampleCycle == long.MinValue)
            {
                return false;
            }

            _iplPipelineState = _iplPipelineState.SampleNext(
                pinLevel,
                pinChangeCycle,
                _lastInterruptSampleCycle,
                _lastInterruptSample.Immediate,
                _lastInterruptSample.IncludeSetupBoundary,
                out var sampledLevel);
            return sampledLevel > (interruptMask & 7);
        }

        public void BeginSubroutine(uint address, uint stackPointer, uint returnAddress)
        {
            // A host subroutine entry may resume an ordinary host-requested halt,
            // but a catastrophic group-0 fault requires a CPU reset.
            if (_addressErrorDoubleFaultHalted) return;
            State.SetActiveStackPointer(stackPointer);
            PushLong(returnAddress);
            SetProgramCounterAndFlushPrefetch(address);
            State.Halted = false;
            State.Stopped = false;
        }

        public void RequestInterrupt(int level, uint vectorAddress)
        {
            if (level <= 0 || State.Halted)
            {
                return;
            }

            var mask = (State.StatusRegister >> 8) & 0x07;
            if (level <= mask && level != 7)
            {
                return;
            }

            try
            {
                var resumeCycles = State.Stopped ? _stoppedInterruptResumeCycles : 0;
                _stoppedInterruptResumeCycles = 0;
                State.Stopped = false;
                // Recognition has already enforced the MC68000 IPL setup window
                // against the instruction's late poll. Exception entry begins at
                // the live architectural/physical tail; do not charge setup twice.
                // A taken Bcc may leave a successor beyond its opcode/IPL fence.
                // Retain that chained transfer only once the first target word is
                // physically ready; otherwise the accepted interrupt abandons it.
                var hasCancellableBranchSuccessor =
                    _exceptionEntryNotBeforeCycle < _cpuRetireBusCycle;
                var preserveStartedBranchSuccessor =
                    M68000BranchInterruptTransition.HasRetainedCompletedTargetWord(
                        hasCancellableBranchSuccessor,
                        _prefetchCount,
                        _prefetchCompletedCycle0,
                        State.Cycles);
                var interruptFenceCycle =
                    M68000BranchInterruptTransition.GetExceptionEntryFence(
                        preserveStartedBranchSuccessor,
                        _exceptionEntryNotBeforeCycle,
                        _prefetchCompletedCycle0);
                var interruptStartCycle = Math.Max(
                    State.Cycles + resumeCycles + _interruptEntryBranchTailAdjustmentCycles,
                    interruptFenceCycle);
                _interruptEntryBranchTailAdjustmentCycles = 0;
                _deferredCpuInstructionTiming?.FlushDeferredCpuInstructionTiming(ref interruptStartCycle);
                State.Cycles = interruptStartCycle;
                _exceptionEntryNotBeforeCycle = 0;
                _cpuBusCycle = preserveStartedBranchSuccessor
                    ? Math.Max(_cpuBusCycle, interruptStartCycle)
                    : interruptStartCycle;
                _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, interruptStartCycle);
                var savedStatusRegister = State.StatusRegister;
                State.RecordException((int)(vectorAddress / 4), State.ProgramCounter, savedStatusRegister);
                State.StatusRegister = (ushort)((savedStatusRegister & ~M68kCpuState.Trace & 0xF8FF) |
                    ((level & 7) << 8) |
                    M68kCpuState.Supervisor);

                var stackedProgramCounter = State.ProgramCounter;
                var frameFormatWord = GetInterruptFrameFormatWord(vectorAddress);
                var stackPointer = State.A[7] - (frameFormatWord.HasValue ? 8u : 6u);
                State.SetActiveStackPointer(stackPointer);

                AdvanceInterruptInternalCycles(6);
                WriteWord(stackPointer + 4, (ushort)stackedProgramCounter);
                PerformInterruptAcknowledge(level);
                AdvanceInterruptInternalCycles(4);
                WriteWord(stackPointer, savedStatusRegister);
                WriteWord(stackPointer + 2, (ushort)(stackedProgramCounter >> 16));
                if (frameFormatWord.HasValue)
                {
                    WriteWord(stackPointer + 6, frameFormatWord.Value);
                }

                var target = ReadLong(GetInterruptVectorAddress(vectorAddress));
                SetProgramCounterAndFlushPrefetch(target);
                PrefetchInterruptTarget(target);
                var completedCycle = interruptStartCycle + 44;
                if (State.Cycles < completedCycle)
                {
                    State.Cycles = completedCycle;
                }

                _cpuBusCycle = Math.Max(_cpuBusCycle, State.Cycles);
                _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, State.Cycles);
            }
            catch (M68kAddressErrorException)
            {
                // Fault entry already completed or halted. Do not resume the
                // interrupted exception sequence or expose an internal unwind.
            }
        }

        void IM68kJitFallbackFetchSynchronization.SynchronizeInstructionFetch()
            => ResetPrefetchPipeline();

        bool IM68000PipelineStateTransfer.IsNextBusTransferAt(long cycle, int clocksAfterReady)
            => cycle == _cpuBusCycle && cycle - _cpuBusReadyCycle == clocksAfterReady;

        M68000PipelineState IM68000PipelineStateTransfer.ExportM68000PipelineState()
            => new M68000PipelineState(
                _prefetchAddress,
                _prefetchWord0,
                _prefetchWord1,
                _prefetchCompletedCycle0,
                _prefetchCompletedCycle1,
                _prefetchDeferredCpuBusBatchEligible0,
                _prefetchDeferredCpuBusBatchEligible1,
                _prefetchCount,
                _consumeWithoutPrefetch,
                _skipRetirePrefetchTopUp,
                _cpuBusCycle,
                _cpuBusReadyCycle,
                _cpuRetireBusCycle,
                _pendingInternalCycles,
                _hasPendingPrefetch,
                _pendingPrefetchAddress,
                _pendingPrefetchEarliestCycle,
                _exceptionEntryNotBeforeCycle,
                _pendingPrefetchBlocksInstructionEntry,
                _prefetchTimingToken0,
                _prefetchTimingToken1,
                _pendingPrefetchPublicationPhase,
                _pendingPrefetchRetirementFloor,
                _pendingPrefetchPublicationContext,
                _pendingPrefetchVirtualRequestedCycle,
                _instructionFetchPublicationGroup,
                _nextInstructionFollowsExpiredDbcc,
                _interruptEntryBranchTailAdjustmentCycles,
                _iplPipelineState,
                _lastInterruptSampleCycle)
            {
                LastBusReadyTimingToken = _cpuBusReadyTimingToken,
                LastInterruptSampleTimingToken = _lastInterruptSample.DeferredFetchToken,
                LastInterruptSampleImmediate = _lastInterruptSample.Immediate,
                LastInterruptSampleIncludesSetupBoundary = _lastInterruptSample.IncludeSetupBoundary,
                PendingPrefetchAddressPhaseIssued =
                    _pendingPrefetchAddressPhaseIssued
            };

        void IM68000PipelineStateTransfer.ImportM68000PipelineState(in M68000PipelineState state)
        {
            _prefetchAddress = state.PrefetchAddress;
            _prefetchWord0 = state.Word0;
            _prefetchWord1 = state.Word1;
            _prefetchCompletedCycle0 = state.ReadyCycle0;
            _prefetchCompletedCycle1 = state.ReadyCycle1;
            _prefetchTimingToken0 = state.TimingToken0;
            _prefetchTimingToken1 = state.TimingToken1;
            _prefetchDeferredCpuBusBatchEligible0 = state.DeferredBatchEligible0;
            _prefetchDeferredCpuBusBatchEligible1 = state.DeferredBatchEligible1;
            _prefetchCount = state.PrefetchCount;
            _consumeWithoutPrefetch = state.ConsumeWithoutPrefetch;
            _skipRetirePrefetchTopUp = state.SkipRetirePrefetchTopUp;
            _cpuBusCycle = state.NextBusTransferCycle;
            _cpuBusReadyCycle = state.LastBusReadyCycle;
            _cpuBusReadyTimingToken = state.LastBusReadyTimingToken;
            _cpuRetireBusCycle = state.RetireBusCycle;
            _pendingInternalCycles = state.PendingInternalCycles;
            _hasPendingPrefetch = state.HasPendingPrefetch;
            _pendingPrefetchAddress = state.PendingPrefetchAddress;
            _pendingPrefetchEarliestCycle = state.PendingPrefetchEarliestCycle;
            _pendingPrefetchAddressPhaseIssued =
                state.PendingPrefetchAddressPhaseIssued;
            _pendingPrefetchPublicationPhase = state.PendingPublicationPhase;
            _pendingPrefetchRetirementFloor = state.PendingRetirementFloor;
            _pendingPrefetchPublicationContext = state.PendingPublicationContext;
            _pendingPrefetchVirtualRequestedCycle = state.PendingVirtualRequestedCycle;
            _pendingPrefetchBlocksInstructionEntry =
                state.PendingBlocksInstructionEntry;
            _exceptionEntryNotBeforeCycle = state.ExceptionEntryNotBeforeCycle;
            _instructionFetchPublicationGroup = state.PublicationGroup;
            _nextInstructionFollowsExpiredDbcc =
                state.NextInstructionFollowsExpiredDbcc;
            _interruptEntryBranchTailAdjustmentCycles =
                state.InterruptEntryBranchTailAdjustmentCycles;
            _iplPipelineState = state.IplPipelineState == default
                ? M68000IplPipelineState.Reset
                : state.IplPipelineState;
            _lastInterruptSample = new M68000InterruptSample(
                state.LastInterruptSampleCycle,
                state.LastInterruptSampleTimingToken,
                state.LastInterruptSampleImmediate,
                state.LastInterruptSampleIncludesSetupBoundary);
            RegisterDeferredInterruptSamples();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AdvanceInterruptInternalCycles(int cycles)
        {
            State.Cycles += cycles;
        }

        private void PerformInterruptAcknowledge(int level)
        {
            // IACK uses the CPU-space/autovector handshake, not an Agnus data
            // slot. The preceding stack write has completed; adding the chip
            // bus's address-to-grant phase here would charge it a second time.
            var cycle = Math.Max(State.Cycles, _cpuBusReadyCycle);
            var requestedCycle = cycle;
            cycle += 4;
            CompleteCpuBusAccess(cycle);
            RecordCpuBusPhase(
                GetCpuBusAddress(0x00FF_FFF1u | ((uint)(level & 7) << 1)),
                M68kOperandSize.Word,
                requestedCycle,
                cycle,
                M68kBusAccessKind.CpuInterruptAcknowledge,
                isWrite: false);
        }

        private void PrefetchInterruptTarget(uint target)
        {
            _prefetchAddress = target;
            _prefetchCount = 0;
            _prefetchDeferredCpuBusBatchEligible0 = false;
            _prefetchDeferredCpuBusBatchEligible1 = false;
            _prefetchTimingToken0 = 0;
            _prefetchTimingToken1 = 0;
            var firstReadyCycle = TopUpPrefetchOne();
            State.Cycles = Math.Max(State.Cycles, firstReadyCycle);
            // The exception microsequence separates IR and IRC by two internal
            // clocks. They advance CPU control without reserving an Agnus slot;
            // the subsequent IRC read still begins with its ordinary address
            // phase.
            AdvanceInterruptInternalCycles(2);
            var secondReadyCycle = TopUpPrefetchOne();
            State.Cycles = Math.Max(State.Cycles, secondReadyCycle);
        }

        private bool DecodeMove(ushort opcode, uint instructionPc)
        {
            var size = ((opcode >> 12) & 0x03) switch
            {
                1 => M68kOperandSize.Byte,
                2 => M68kOperandSize.Long,
                3 => M68kOperandSize.Word,
                _ => (M68kOperandSize)0
            };
            if (size == 0)
            {
                return false;
            }

            var srcMode = (opcode >> 3) & 7;
            var srcReg = opcode & 7;
            var destMode = (opcode >> 6) & 7;
            var destReg = (opcode >> 9) & 7;
            if (size == M68kOperandSize.Byte && (srcMode == 1 || destMode == 1))
            {
                RaiseException(4, instructionPc, 34);
                return true;
            }

            if (destMode != 1 && !IsDataAlterableEffectiveAddress(destMode, destReg))
            {
                RaiseException(4, instructionPc, 34);
                return true;
            }

            if (srcMode == 3 && destMode == 0 && IsM68000TimedPostincrementMove(size))
            {
                ExecuteMovePostincrementToData(srcReg, destReg, size);
                return true;
            }

            SampleMoveImmediatePostincrementIpl(srcMode, srcReg, destMode, size);
            var moveWritesMemory = destMode != 1 && destMode != 0;
            var src = ResolveEaWithoutPrefetchTopUp(
                srcMode,
                srcReg,
                size,
                completeWordPostIncrementBeforeRead: size == M68kOperandSize.Word);
            if (size == M68kOperandSize.Word && !src.IsRegister)
            {
                AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
            }

            var refillAfterAbsoluteLongWrite = M68000MoveRefillsAfterAbsoluteLongWrite(
                srcMode, srcReg, destMode, destReg, size);
            var sampleIplBetweenWords = PrepareMoveSourceRead(srcMode, srcReg, destMode, size, src.Address);
            var value = sampleIplBetweenWords
                ? src.ReadLongWithIplSampleBetweenWords(immediateIpl: true)
                : src.Read(splitLongword: destMode == 3 && IsTimedM68000LongMove(size));
            if (!moveWritesMemory && (sampleIplBetweenWords ||
                (IsTimedM68000LongMove(size) && srcMode == 7 && srcReg == 4)))
            {
                SampleM68000IplAtCurrentBusPhase();
                CompleteM68000LongMoveToRegister(destMode, destReg, value, src.EaCycles);
                return true;
            }
            if (!moveWritesMemory)
            {
                PrefetchFallthroughAfterMoveSourceRead(
                    sampleIplAfterDataPhase:
                        size == M68kOperandSize.Word &&
                        srcMode == 2 &&
                        destMode == 0);
            }
            var updateNegativeZeroBeforeWrite =
                (size == M68kOperandSize.Word && destMode is 2 or 3 or 4 or 5 or 6 or 7) ||
                (size == M68kOperandSize.Long &&
                ((srcMode == 4 && destMode is not 2 and not 3) ||
                    (srcMode == 3 && destMode == 6) ||
                    destMode == 4 || destMode == 6 ||
                    (srcMode == 2 && destMode == 5) ||
                    (srcMode == 3 && destMode == 5) ||
                    (srcMode == 5 && destMode == 5) ||
                    (srcMode == 6 && destMode == 5) ||
                    (srcMode == 7 && srcReg == 4 && destMode == 5) ||
                    (srcMode == 7 && srcReg == 3 && destMode == 5) ||
                    (srcMode == 7 && srcReg == 1 && destMode == 5) ||
                    (srcMode == 0 && destMode == 5) ||
                    (srcMode == 1 && destMode == 5) ||
                    (destMode == 7 && destReg <= 1 && (srcMode != 3 || destReg == 0))));
            var updateZeroBeforeWrite = size == M68kOperandSize.Long &&
                ((srcMode == 5 && srcReg == 7) ||
                    (srcMode == 4 && destMode == 2 &&
                        !(destReg <= 1 || (destReg == 6 && srcReg == 0))) ||
                    (srcMode == 7 && srcReg == 1 && destMode == 2));
            var updateLowWordNegativeBeforeWrite = size == M68kOperandSize.Long &&
                ((srcMode == 6 && destMode is 2 or 3) ||
                    (srcMode == 2 && (destMode == 3 ||
                        (destMode == 2 && destReg == 2) ||
                        (srcReg == 7 && destMode == 2))) ||
                    (srcMode == 3 && (destMode is 2 or 3 || (destMode == 7 && destReg == 1))) ||
                    (srcMode == 4 && destMode == 3) ||
                    (srcMode == 5 && destMode is 2 or 3) ||
                    (srcMode == 7 && srcReg == 0 && destMode == 3) ||
                    (srcMode == 7 && srcReg == 2 && destMode == 2 && destReg == 6) ||
                    (srcMode == 7 && srcReg == 2 && destMode is 3 or 5));
            var clearNegativeZeroBeforeWrite = size == M68kOperandSize.Long &&
                destMode == 2 &&
                ((srcMode == 4 && (destReg <= 1 || (destReg == 6 && srcReg == 0))) ||
                    (srcMode == 2 && srcReg != 7 && destReg != 2) ||
                    (srcMode == 7 && srcReg is 2 or 3 && !(srcReg == 2 && destReg == 6)));
            var preserveOverflowUntilSuccessfulWrite = size == M68kOperandSize.Long &&
                ((destMode == 6 && srcMode is 0 or 1) ||
                    (srcMode == 0 && destMode == 5) ||
                    (srcMode == 1 && destMode == 5) ||
                    (srcMode == 7 && srcReg == 4 && destMode == 5));
            var preserveCarryUntilSuccessfulWrite = size == M68kOperandSize.Long &&
                ((destMode == 6 && destReg != 7 && srcMode is 0 or 1) ||
                    (srcMode == 0 && destMode == 6) ||
                    (srcMode == 1 && destMode == 6) ||
                    (srcMode == 0 && destMode == 5) ||
                    (srcMode == 1 && destMode == 5));
            var deferConditionCodesUntilSuccessfulWrite = size == M68kOperandSize.Long &&
                ((srcMode == 7 && srcReg == 4 && destMode is 2 or 3) ||
                    (srcMode is 0 or 1 && destMode is 2 or 3));
            if (!PrepareM68000MoveDestination(srcMode, destMode, size) &&
                size == M68kOperandSize.Byte && srcMode == 4 && destMode == 4 &&
                _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames)
            {
                PrefetchFallthroughAfterMoveSourceRead();
            }

            var dest = moveWritesMemory
                ? ResolveEaWithoutPrefetchTopUp(
                    destMode,
                    destReg,
                    size,
                    write: true,
                    addressErrorStackedProgramCounterOffset: GetMoveDestinationAddressErrorStackedProgramCounterOffset(size, srcMode, destMode, destReg))
                : ResolveEa(
                    destMode,
                    destReg,
                    size,
                    write: true,
                    addressErrorStackedProgramCounterOffset: GetMoveDestinationAddressErrorStackedProgramCounterOffset(size, srcMode, destMode, destReg));
            // MOVEA does not alter the condition codes.
            if (destMode != 1)
            {
                if (!preserveOverflowUntilSuccessfulWrite && !deferConditionCodesUntilSuccessfulWrite)
                {
                    State.SetFlag(M68kCpuState.Overflow, false);
                }

                if (!deferConditionCodesUntilSuccessfulWrite)
                {
                    if (!preserveCarryUntilSuccessfulWrite)
                    {
                        State.SetFlag(M68kCpuState.Carry, false);
                    }

                    if (updateNegativeZeroBeforeWrite)
                    {
                        State.SetNegativeZero(value, size);
                    }
                    else if (updateZeroBeforeWrite)
                    {
                        State.SetFlag(M68kCpuState.Zero, (value & M68kCpuState.Mask(size)) == 0);
                    }
                    else if (updateLowWordNegativeBeforeWrite)
                    {
                        State.SetFlag(M68kCpuState.Negative, (value & 0x8000) != 0);
                        State.SetFlag(M68kCpuState.Zero, false);
                    }
                    else if (clearNegativeZeroBeforeWrite)
                    {
                        State.SetFlag(M68kCpuState.Negative, false);
                        State.SetFlag(M68kCpuState.Zero, false);
                    }
                }
            }

            if (size == M68kOperandSize.Word && destMode == 4)
            {
                UsePrefetchedInstructionWordForAddressErrorFrame();
            }

            if (size == M68kOperandSize.Word && destMode != 4 && !dest.IsRegister && (dest.Address & 1) != 0)
            {
                AddInstructionCycles(GetMoveWordDestinationWriteFaultCycles(src.EaCycles, destMode, destReg));
            }
            else if (size == M68kOperandSize.Word && destMode == 4 && !dest.IsRegister && (dest.Address & 1) != 0)
            {
                AddInstructionCycles(EstimateMoveCycles(src.EaCycles, destMode, destReg, size) + 4);
            }
            else if (size == M68kOperandSize.Long && !dest.IsRegister && (dest.Address & 1) != 0)
            {
                var cycles = EstimateMoveCycles(src.EaCycles, destMode, destReg, size);
                AddInstructionCycles(GetMoveLongDestinationWriteFaultCycles(cycles, destMode, destReg));
            }

            if (size == M68kOperandSize.Word &&
                srcMode == 0 &&
                destMode == 3 &&
                !dest.IsRegister &&
                (dest.Address & 1) == 0)
            {
                AddInstructionCycles(8);
            }

            if (moveWritesMemory &&
                !dest.IsRegister &&
                MoveDestinationHasExtensionWord(destMode, destReg) &&
                !refillAfterAbsoluteLongWrite)
            {
                PrefetchNextOpcodeBeforeMoveMemoryWriteback(
                    sampleIplBeforeWrite: size == M68kOperandSize.Long && srcMode == 1 &&
                        destMode == 5 && (dest.Address & 1) == 0);
            }

            SampleMoveIplBeforeWriteback(size, srcMode, srcReg, destMode, dest.Address);
            dest.Write(value, moveIplSample:
                GetM68000LongMoveIplSample(size, srcMode, srcReg, destMode, destReg));
            if (refillAfterAbsoluteLongWrite)
            {
                CompleteM68000MovePrefetchAfterAbsoluteLongWrite(sampleIplAfterWriteback: size != M68kOperandSize.Long);
            }
            else if (moveWritesMemory && !dest.IsRegister)
            {
                PrefetchFallthroughAfterMemoryWriteback(requireTransferRetirementEdge:
                    size == M68kOperandSize.Long && srcMode == 0 && destMode == 3 &&
                    !UsesFormatWordExceptionFrames);
            }

            if (destMode != 1 && deferConditionCodesUntilSuccessfulWrite)
            {
                State.SetNegativeZero(value, size);
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
            }
            else if (destMode != 1 && (updateZeroBeforeWrite || updateLowWordNegativeBeforeWrite))
            {
                State.SetNegativeZero(value, size);
            }
            else if (destMode != 1 && !updateNegativeZeroBeforeWrite && !updateZeroBeforeWrite)
            {
                State.SetNegativeZero(value, size);
            }
            else if (destMode != 1 && preserveOverflowUntilSuccessfulWrite)
            {
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
            }

            AddInstructionCycles(EstimateMoveCycles(src.EaCycles, destMode, destReg, size));

            return true;
        }

        private bool DecodeMoveq(ushort opcode)
        {
            if ((opcode & 0xF100) != 0x7000)
            {
                return false;
            }

            var reg = (opcode >> 9) & 7;
            State.D[reg] = (uint)unchecked((int)(sbyte)(opcode & 0xFF));
            State.SetNegativeZeroLong(State.D[reg]);
            State.SetFlag(M68kCpuState.Overflow, false);
            State.SetFlag(M68kCpuState.Carry, false);
            AddInstructionCycles(4);
            return true;
        }

        private bool DecodeBranch(ushort opcode, uint instructionPc)
        {
            if ((opcode & 0xF000) != 0x6000)
            {
                return false;
            }

			var condition = (opcode >> 8) & 0x0F;
			var displacement = opcode & 0xFF;
			var branchBase = State.ProgramCounter;
			var taken = condition < 2 || CheckCondition(condition);
			var dependentWordBranch = displacement == 0 && !_useM68020BriefIndexedAddressing &&
				(condition == 1 || (condition == 0 && !UsesFormatWordExceptionFrames));
			if (!dependentWordBranch)
			{
                AddPendingInternalCycles(taken ? 2 : 4);
			}
			if (condition >= 2 && displacement != 0)
			{
				CommitStartedConditionalBranchFallthroughPrefetch();
			}
            _consumeWithoutPrefetch = taken;
            int offset;
            if (displacement == 0)
            {
                offset = unchecked((short)FetchWord());
            }
            else
            {
                offset = unchecked((sbyte)displacement);
            }
            _consumeWithoutPrefetch = false;
			if (dependentWordBranch)
			{
				// The IRC word displacement is an operand dependency.
				// Its transfer must finish before the branch's two internal CPU
				// cycles; otherwise a future-ready word absorbs that phase.
				AddPendingInternalCycles(2);
			}

            if (condition == 1)
            {
                var target = (uint)(branchBase + offset);
                if ((target & 1) != 0)
                {
                    AddInstructionCycles(18);
                    PushBranchReturnAddress(State.ProgramCounter);
                    BranchTo(target, target);
                    return true;
                }

                PushBranchReturnAddress(State.ProgramCounter);
                if (_useM68020BriefIndexedAddressing)
                {
                    SetProgramCounterAndFlushPrefetch(target);
                    AddInstructionCycles(18);
                    return true;
                }

                AddInstructionCycles(18);
                BranchToAndRefillTarget(
                    target,
                    target,
                    interruptibleTargetFetch: false,
                    branchTransitionKind: M68kBranchInterruptTransitionKind.None);
                return true;
            }

            if (condition == 2 || condition == 3)
            {
                var carryOrZero = (State.StatusRegister & (M68kCpuState.Carry | M68kCpuState.Zero)) != 0;
                if (condition == 2 ? !carryOrZero : carryOrZero)
                {
                    var target = (uint)(branchBase + offset);
                    if (_instructionFrequency.Enabled)
                    {
                        _instructionFrequency.RecordTakenBranch(instructionPc, opcode, target, displacement == 0 ? 4 : 2);
                    }

                    AddInstructionCycles(displacement == 0 ? 10 : 10);
                    BranchToAndRefillTarget(
                        target,
                        branchBase,
                        interruptibleTargetFetch: true,
                        branchTransitionKind: M68kBranchInterruptTransitionKind.Conditional);
                }
                else
                {
                    _ = instructionPc;
                    AddInstructionCycles(displacement == 0 ? 12 : 8);
                    CompleteConditionalBranchFallthrough(displacement == 0);
                }

                return true;
            }

            if (condition == 6)
            {
                if ((State.StatusRegister & M68kCpuState.Zero) == 0)
                {
                    var target = (uint)(branchBase + offset);
                    if (_instructionFrequency.Enabled)
                    {
                        _instructionFrequency.RecordTakenBranch(instructionPc, opcode, target, displacement == 0 ? 4 : 2);
                    }

                    AddInstructionCycles(displacement == 0 ? 10 : 10);
                    BranchToAndRefillTarget(
                        target,
                        branchBase,
                        interruptibleTargetFetch: true,
                        branchTransitionKind: M68kBranchInterruptTransitionKind.Conditional);
                }
                else
                {
                    _ = instructionPc;
                    AddInstructionCycles(displacement == 0 ? 12 : 8);
                    CompleteConditionalBranchFallthrough(displacement == 0);
                }

                return true;
            }

            if (condition == 7)
            {
                if ((State.StatusRegister & M68kCpuState.Zero) != 0)
                {
                    var target = (uint)(branchBase + offset);
                    if (_instructionFrequency.Enabled)
                    {
                        _instructionFrequency.RecordTakenBranch(instructionPc, opcode, target, displacement == 0 ? 4 : 2);
                    }

                    AddInstructionCycles(displacement == 0 ? 10 : 10);
                    BranchToAndRefillTarget(
                        target,
                        branchBase,
                        interruptibleTargetFetch: true,
                        branchTransitionKind: M68kBranchInterruptTransitionKind.Conditional);
                }
                else
                {
                    _ = instructionPc;
                    AddInstructionCycles(displacement == 0 ? 12 : 8);
                    CompleteConditionalBranchFallthrough(displacement == 0);
                }

                return true;
            }

            if (CheckCondition(condition))
            {
                var target = (uint)(branchBase + offset);
                if (_instructionFrequency.Enabled)
                {
                    _instructionFrequency.RecordTakenBranch(instructionPc, opcode, target, displacement == 0 ? 4 : 2);
                }

                AddInstructionCycles(displacement == 0 ? 10 : 10);
                BranchToAndRefillTarget(
                    target,
                    branchBase,
                    interruptibleTargetFetch: true,
                    branchTransitionKind: condition == 0
                        ? M68kBranchInterruptTransitionKind.Unconditional
                        : M68kBranchInterruptTransitionKind.Conditional);
            }
            else
            {
                _ = instructionPc;
                AddInstructionCycles(displacement == 0 ? 12 : 8);
                CompleteConditionalBranchFallthrough(displacement == 0);
            }

            return true;
        }

        protected virtual bool SupportsMoves => false;

        private bool DecodeLine0(ushort opcode, uint instructionPc)
        {
            if (Has68010SystemInstructions && (opcode & 0xFF00) == 0x0E00 && (opcode & 0xC0) != 0xC0)
                return DecodeMoves(opcode, instructionPc);
            if (DecodeImmediateToStatusRegister(opcode, instructionPc))
            {
                return true;
            }

            if ((opcode & 0xF138) == 0x0108)
            {
                ExecuteMovep(opcode);
                return true;
            }

            if ((opcode & 0xFFC0) == 0x0800 && TryDecodeImmediateBtst(opcode))
            {
                return true;
            }

            if ((opcode & 0xFF00) is 0x0800 or 0x0840 or 0x0880 or 0x08C0)
            {
                var bit = FetchWord() & 31;
                var operation = (opcode >> 6) & 3;
                var bitMode = (opcode >> 3) & 7;
                var bitReg = opcode & 7;
                if (!IsDataAlterableEffectiveAddress(bitMode, bitReg))
                {
                    RaiseException(4, instructionPc, 34);
                    return true;
                }

                if (TryExecuteM68000MemoryBitModify(operation, bitMode, bitReg, (uint)bit, immediate: true))
                    return true;

                var bitSize = bitMode == 0 ? M68kOperandSize.Long : M68kOperandSize.Byte;
                if (bitMode == 7 && bitReg == 1)
                {
                    var address = FetchLong();
                    var absoluteValue = (uint)ReadByte(address);
                    var absoluteMask = 1u << (int)(bit & 7);
                    State.SetFlag(M68kCpuState.Zero, (absoluteValue & absoluteMask) == 0);
                    if (operation != 0)
                    {
                        absoluteValue = operation switch
                        {
                            1 => absoluteValue ^ absoluteMask,
                            2 => absoluteValue & ~absoluteMask,
                            _ => absoluteValue | absoluteMask
                        };
                        WriteByte(address, (byte)absoluteValue);
                    }

                    AddInstructionCycles(GetImmediateBitChangeCycles(operation, bitMode, bitReg, bit));
                    return true;
                }

                if (bitMode == 0)
                {
                    // Data-register direct: no effective-address operand, no bus
                    // access, and the bit number is already masked to 31.
                    ExecuteDataRegisterBitOperation(operation, bitReg, (int)bit);
                    var cycles = operation == 0
                        ? GetImmediateBtstCycles(bitMode, bitReg)
                        : GetImmediateBitChangeCycles(operation, bitMode, bitReg, bit);
                    if (operation == 0)
                    {
                        AddInstructionCycles(cycles);
                    }
                    else
                    {
                        CompleteM68000PrefetchWithInternalTail(cycles, cycles - 8, sampleIplBeforeFetch: true);
                    }
                    return true;
                }

                var bitEa = ResolveEa(bitMode, bitReg, bitSize, write: operation != 0);
                if (operation == 0)
                    SampleM68000IplAtCurrentBusPhase();
                var value = bitEa.Read();
                var mask = 1u << (int)(bitMode == 0 ? bit : bit & 7);
                State.SetFlag(M68kCpuState.Zero, (value & mask) == 0);
                if (operation != 0)
                {
                    value = operation switch
                    {
                        1 => value ^ mask,
                        2 => value & ~mask,
                        _ => value | mask
                    };
                    bitEa.Write(value);
                }

                AddInstructionCycles(operation == 0
                    ? GetImmediateBtstCycles(bitMode, bitReg)
                    : GetImmediateBitChangeCycles(operation, bitMode, bitReg, bit));
                return true;
            }

            if ((opcode & 0xF100) == 0x0100)
            {
                var bitRegister = (opcode >> 9) & 7;
                var operation = (opcode >> 6) & 3;
                var bitMode = (opcode >> 3) & 7;
                var bitReg = opcode & 7;
                var validBitEffectiveAddress = operation == 0
                    ? IsBitTestEffectiveAddress(bitMode, bitReg)
                    : IsDataAlterableEffectiveAddress(bitMode, bitReg);
                if (!validBitEffectiveAddress)
                {
                    if (bitMode == 7 && bitReg == 4 && operation == 0)
                    {
                        var immediateValue = FetchWord();
                        var immediateBit = State.D[bitRegister] & 7u;
                        var immediateMask = 1u << (int)immediateBit;
                        State.SetFlag(M68kCpuState.Zero, (immediateValue & immediateMask) == 0);
                        AddInstructionCycles(10);
                        return true;
                    }

                    RaiseException(4, instructionPc, 34);
                    return true;
                }

                var bitSize = bitMode == 0 ? M68kOperandSize.Long : M68kOperandSize.Byte;
                if (bitMode == 0)
                {
                    var registerBit = (int)(State.D[bitRegister] & 31u);
                    ExecuteDataRegisterBitOperation(operation, bitReg, registerBit);
                    AddInstructionCycles(operation == 0
                        ? GetDynamicBtstCycles(bitMode, bitReg)
                        : GetDynamicBitChangeCycles(operation, bitMode, bitReg, (uint)registerBit));
                    return true;
                }

                if (TryExecuteM68000MemoryBitModify(operation, bitMode, bitReg, State.D[bitRegister], immediate: false))
                    return true;

                var timedIndexedBitChange = operation != 0 && bitMode == 6 && !UsesFormatWordExceptionFrames;
                var timedIndirectBset = operation == 3 && bitMode is 2 or 5 && !UsesFormatWordExceptionFrames;
                if (timedIndexedBitChange)
                    AddPendingInternalCycles(2);
                else if (operation == 0)
                    ChargeM68000IndexedBtstAddressCycles(bitMode, bitReg);

                var bitEa = ResolveEa(bitMode, bitReg, bitSize, write: operation != 0);
                if (operation == 0 || timedIndexedBitChange || timedIndirectBset)
                    SampleM68000IplAtCurrentBusPhase(immediate: timedIndirectBset);
                var value = bitEa.Read();
                var bit = State.D[bitRegister] & (bitMode == 0 ? 31u : 7u);
                var writeDelay = timedIndexedBitChange && operation == 2 ? 2 : 0;
                // The 68000 refills the queue between the read and write of
                // dynamic BSET with indirect or displacement addressing.
                if (timedIndexedBitChange || timedIndirectBset)
                {
                    CommitRequiredSequentialFinalPrefetch();
                    if (writeDelay != 0)
                        AddPendingInternalCycles(writeDelay);
                }
                var mask = 1u << (int)bit;
                State.SetFlag(M68kCpuState.Zero, (value & mask) == 0);
                if (operation == 0 && !_useM68020BriefIndexedAddressing)
                    CommitRequiredSequentialFinalPrefetch();
                if (operation != 0)
                {
                    value = operation switch
                    {
                        1 => value ^ mask,
                        2 => value & ~mask,
                        _ => value | mask
                    };
                    bitEa.Write(value);
                }

                AddInstructionCycles(operation == 0
                    ? GetDynamicBtstCycles(bitMode, bitReg)
                    : GetDynamicBitChangeCycles(operation, bitMode, bitReg, bit) + writeDelay);
                return true;
            }

            if (opcode == 0x0C39)
            {
                var compareImmediate = FetchWord() & 0xFFu;
                var compareAddress = FetchLong();
                var compareDestination = ReadByte(compareAddress);
                SetCompareByteFlags(compareDestination, compareImmediate);
                if (!_useM68020BriefIndexedAddressing)
                {
                    CommitRequiredSequentialFinalPrefetch();
                }
                AddInstructionCycles(GetCmpiCycles(M68kOperandSize.Byte, 7, 1));
                return true;
            }

            var high = opcode & 0xFF00;
            if (high != 0x0000 && high != 0x0200 && high != 0x0400 && high != 0x0600 && high != 0x0A00 && high != 0x0C00)
            {
                return false;
            }

            var size = DecodeImmediateSize(opcode);
            if (size == 0)
            {
                RaiseException(4, instructionPc, 34);
                return true;
            }

            var mode = (opcode >> 3) & 7;
            var reg = opcode & 7;
            if (!IsDataAlterableEffectiveAddress(mode, reg))
            {
                RaiseException(4, instructionPc, 34);
                return true;
            }

            var writesEffectiveAddress = high != 0x0C00;
            var longImmediateRegisterArithmetic =
                mode == 0 &&
                size == M68kOperandSize.Long &&
                high is 0x0400 or 0x0600;
            var immediate = FetchImmediate(size, longImmediateRegisterArithmetic);
            if (mode == 0 && !longImmediateRegisterArithmetic)
            {
                SampleM68000IplAtQueuedOpcode();
            }
            AddInstructionCycles(GetImmediateFetchCycles(size));
            var timedLongMemory = PrepareM68000LongMemoryOperand(mode, reg, size);
            var addressErrorStackedProgramCounterOffset = writesEffectiveAddress &&
                size == M68kOperandSize.Long &&
                mode is 4 or 5 or 6
                    ? -2
                    : 0;
            var ea = ResolveEa(
                mode,
                reg,
                size,
                write: writesEffectiveAddress,
                completeWordPostIncrementBeforeRead: size == M68kOperandSize.Word,
                addressErrorStackedProgramCounterOffset: addressErrorStackedProgramCounterOffset);
            if (writesEffectiveAddress && size == M68kOperandSize.Long && mode == 4)
            {
                SetAddressRegister(reg, ea.Address);
            }

            if (size != M68kOperandSize.Long && !ea.IsRegister)
            {
                AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
            }

            var prefetchBeforeWriteback = writesEffectiveAddress && !ea.IsRegister;
            var destination = timedLongMemory ? ea.ReadLongWithIplSampleBetweenWords(immediateIpl: true) : ea.Read();
            if (prefetchBeforeWriteback)
            {
                PrefetchFallthroughBeforeMemoryWriteback();
            }

            switch (high)
            {
                case 0x0000:
                    destination |= immediate;
                    ea.Write(destination, readModifyWrite: true);
                    SetLogicFlags(destination, size);
                    break;
                case 0x0200:
                    destination &= immediate;
                    ea.Write(destination, readModifyWrite: true);
                    SetLogicFlags(destination, size);
                    break;
                case 0x0400:
                    destination = Subtract(destination, immediate, size, setExtend: true);
                    ea.Write(destination, readModifyWrite: true);
                    break;
                case 0x0600:
                    destination = Add(destination, immediate, size, setExtend: true);
                    ea.Write(destination, readModifyWrite: true);
                    break;
                case 0x0A00:
                    destination ^= immediate;
                    ea.Write(destination, readModifyWrite: true);
                    SetLogicFlags(destination, size);
                    break;
                case 0x0C00:
                    _ = Subtract(destination, immediate, size, setExtend: false, storeResult: false);
                    break;
            }

            var nominalCycles = writesEffectiveAddress
                ? GetImmediateAluCycles(mode, reg, size)
                : GetCmpiCycles(size, mode, reg);
            if (mode == 0 && size == M68kOperandSize.Long && _m68000BusCycleTiming is not null)
            {
                CompleteM68000PrefetchWithInternalTail(nominalCycles, writesEffectiveAddress ? 4 : 2);
                return true;
            }

            if (!_useM68020BriefIndexedAddressing && (mode == 0 || !writesEffectiveAddress))
            {
                CommitRequiredSequentialFinalPrefetch();
            }

            AddInstructionCycles(nominalCycles);
            return true;
        }

        private void ExecuteMovep(ushort opcode)
        {
            var dataRegister = (opcode >> 9) & 7;
            var addressRegister = opcode & 7;
            var address = unchecked((uint)(State.A[addressRegister] + unchecked((int)(short)FetchWord())));
            var isLong = (opcode & 0x0040) != 0;
            var registerToMemory = (opcode & 0x0080) != 0;

            if (registerToMemory)
            {
                var value = State.D[dataRegister];
                if (isLong)
                {
                    WriteByte(address, (byte)(value >> 24));
                    WriteByte(unchecked(address + 2), (byte)(value >> 16));
                    WriteByte(unchecked(address + 4), (byte)(value >> 8));
                    WriteByte(unchecked(address + 6), (byte)value);
                }
                else
                {
                    WriteByte(address, (byte)(value >> 8));
                    WriteByte(unchecked(address + 2), (byte)value);
                }
            }
            else if (isLong)
            {
                State.D[dataRegister] =
                    ((uint)ReadByte(address) << 24) |
                    ((uint)ReadByte(unchecked(address + 2)) << 16) |
                    ((uint)ReadByte(unchecked(address + 4)) << 8) |
                    ReadByte(unchecked(address + 6));
            }
            else
            {
                var value = (ushort)((ReadByte(address) << 8) | ReadByte(unchecked(address + 2)));
                WriteDataRegister(dataRegister, value, M68kOperandSize.Word);
            }

            AddInstructionCycles(isLong ? 24 : 16);
        }

        private bool DecodeMoves(ushort opcode, uint instructionPc)
        {
            var mode = (opcode >> 3) & 7; var eaRegister = opcode & 7;
            if (!IsMemoryAlterableEffectiveAddress(mode, eaRegister))
            { RaiseException(4, instructionPc, 34); return true; }
            if (!State.GetFlag(M68kCpuState.Supervisor))
            { RaiseException(8, instructionPc, 34); return true; }
            var extension = FetchWord();
            if ((extension & 0x7FF) != 0)
            { RaiseException(4, instructionPc, 34); return true; }
            var size = DecodeImmediateSize(opcode);
            var register = (extension >> 12) & 7;
            var addressRegister = (extension & 0x8000) != 0;
            var write = (extension & 0x800) != 0;
            // Capture the register before predecrement/postincrement can alias it.
            var source = addressRegister ? State.A[register] : State.D[register];
            var ea = ResolveEa(mode, eaRegister, size, write: write);
            var alternateBus = _bus as IM68kFunctionCodeBus;
            var previous = alternateBus?.AlternateFunctionCode;
            if (alternateBus is not null)
                alternateBus.AlternateFunctionCode = (byte)((write ? State.DestinationFunctionCode : State.SourceFunctionCode) & 7);
            try
            {
                if (write) ea.Write(source);
                else
                {
                    var value = ea.Read();
                    if (addressRegister) SetAddressRegister(register, M68kCpuState.SignExtend(value, size));
                    else WriteDataRegister(register, value, size);
                }
            }
            finally { if (alternateBus is not null) alternateBus.AlternateFunctionCode = previous; }
            AddInstructionCycles(size == M68kOperandSize.Long ? 20 : 16);
            return true;
        }

        private bool DecodeImmediateToStatusRegister(ushort opcode, uint instructionPc)
        {
            if (opcode is not (0x003C or 0x007C or 0x023C or 0x027C or 0x0A3C or 0x0A7C))
            {
                return false;
            }

            var immediate = FetchWord();
            var operation = opcode & 0x0F00;
            var status = State.StatusRegister;
            var result = operation switch
            {
                0x0000 => status | immediate,
                0x0200 => status & immediate,
                0x0A00 => status ^ immediate,
                _ => status
            };

            if ((opcode & 0x0040) == 0)
            {
                SetCcr((ushort)result);
                AddInstructionCycles(20);
                return true;
            }

            if (!State.GetFlag(M68kCpuState.Supervisor))
            {
                RaiseException(8, instructionPc, 34);
                return true;
            }

            State.StatusRegister = (ushort)result;
            AddInstructionCycles(20);
            return true;
        }

        private bool DecodeLine4(ushort opcode, uint instructionPc)
        {
            // The unary group (NEGX, CLR, NEG, NOT, TST) dominates line 4 in
            // real code, while every other form in this method either uses
            // size bits 0b11 or a 0x41/0x48/0x4E prefix. Dispatching it first
            // keeps the hot path off the rare control/supervisor chain below
            // without changing which form any opcode selects.
            var unaryGroup = opcode & 0xFF00;
            if (((opcode >> 6) & 3) != 3 &&
                unaryGroup is 0x4000 or 0x4200 or 0x4400 or 0x4600 or 0x4A00)
            {
                return ExecuteLine4Unary(opcode, instructionPc, unaryGroup);
            }

            switch (opcode)
            {
                case 0x44FC:
                    CompleteMoveToCcr(FetchWord(), 16);
                    return true;
                case 0x46FC:
                    if (!State.GetFlag(M68kCpuState.Supervisor))
                    {
                        RaiseException(8, instructionPc, 34);
                        return true;
                    }

                    State.StatusRegister = FetchWord();
                    AddInstructionCycles(16);
                    return true;
                case 0x4E70:
                    if (!State.GetFlag(M68kCpuState.Supervisor))
                    {
                        RaiseException(8, instructionPc, 34);
                        return true;
                    }

                    FlushDeferredCpuTimingBoundary();
                    _bus.ResetExternalDevices(State.Cycles);
                    AddInstructionCycles(132);
                    return true;
                case 0x4E71:
                    AddInstructionCycles(4);
                    return true;
                case 0x4E72:
                    if (!State.GetFlag(M68kCpuState.Supervisor))
                    {
                        RaiseException(8, instructionPc, 34);
                        return true;
                    }

                    // The 68000 and 68010 stop after the status word and leave
                    // the successor fetch to the eventual exception return.
                    _consumeWithoutPrefetch = !_useM68020BriefIndexedAddressing;
                    State.StatusRegister = FetchWord();
                    _skipRetirePrefetchTopUp = _consumeWithoutPrefetch;
                    _consumeWithoutPrefetch = false;
                    FlushDeferredCpuTimingBoundary();
                    _stoppedInterruptResumeCycles = 0;
                    State.Stopped = true;
                    AddInstructionCycles(4);
                    return true;
                case 0x4E73:
                {
                    if (!State.GetFlag(M68kCpuState.Supervisor))
                    {
                        RaiseException(8, instructionPc, 34);
                        return true;
                    }

                    var framePointer = State.A[7];
                    var statusRegister = ReadWord(framePointer);
                    var programCounter = ReadLong(framePointer + 2);
                    var frameSize = 6u;
                    if (UsesFormatWordExceptionFrames)
                    {
                        var format = ReadWord(framePointer + 6);
                        if (!IsSupportedRteFrameFormat(format) || !ValidateRteFrame(format, framePointer))
                        { RaiseException(14, instructionPc, 34); return true; }
                        if (TryResumeRteFrame(format, framePointer, statusRegister, programCounter)) return true;
                        frameSize = (format & 0xF000) == 0x8000 ? 58u :
                            (format & 0xF000) == 0x2000 ? 12u : 8u;
                    }
                    State.SetActiveStackPointer(framePointer + frameSize);

                    State.StatusRegister = statusRegister;
                    AddInstructionCycles(20);
                    RefillReturnTarget(programCounter, State.ProgramCounter);
                    return true;
                }
                case 0x4E75:
                {
                    var programCounter = PullLong(splitLongword: !_useM68020BriefIndexedAddressing);
                    AddInstructionCycles(16);
                    if (_useM68020BriefIndexedAddressing)
                        BranchTo(programCounter, State.ProgramCounter);
                    else
                        RefillReturnTarget(programCounter, State.ProgramCounter);
                    return true;
                }
                case 0x4E74 when Has68010SystemInstructions:
                {
                    var displacement = (short)FetchWord();
                    var target = PullLong();
                    State.SetActiveStackPointer(unchecked(State.A[7] + (uint)(int)displacement));
                    AddInstructionCycles(16);
                    BranchTo(target, State.ProgramCounter);
                    return true;
                }
                case 0x4E76:
                    if (State.GetFlag(M68kCpuState.Overflow))
                    {
                        RaiseException(7, State.ProgramCounter, 34);
                    }
                    else
                    {
                        AddInstructionCycles(4);
                    }
                    return true;
                case 0x4E77:
                {
                    var conditionCodes = PullWord();
                    var programCounter = PullLong(splitLongword: !_useM68020BriefIndexedAddressing);
                    SetCcr(conditionCodes);
                    AddInstructionCycles(20);
                    if (_useM68020BriefIndexedAddressing)
                        BranchTo(programCounter, State.ProgramCounter);
                    else
                        RefillReturnTarget(programCounter, State.ProgramCounter);
                    return true;
                }
                case 0x4AFC:
                    RaiseException(4, instructionPc, 34);
                    return true;
            }

            if (TryExecuteModelSpecificLine4(opcode, instructionPc))
            {
                return true;
            }

            if (opcode is 0x4E7A or 0x4E7B)
            {
                RaiseException(4, instructionPc, 34);
                return true;
            }

            if ((opcode & 0xFFF0) == 0x4E60)
            {
                if (!State.GetFlag(M68kCpuState.Supervisor))
                {
                    RaiseException(8, instructionPc, 34);
                    return true;
                }

                var reg = opcode & 7;
                if ((opcode & 0x0008) == 0)
                {
                    State.SetUserStackPointer(State.A[reg]);
                }
                else
                {
                    SetAddressRegister(reg, State.UserStackPointer);
                }

                AddInstructionCycles(4);
                return true;
            }

            if ((opcode & 0xFFC0) == 0x40C0)
            {
                if (Has68010SystemInstructions && !State.GetFlag(M68kCpuState.Supervisor))
                {
                    RaiseException(8, instructionPc, 34);
                    return true;
                }
                var mode = (opcode >> 3) & 7;
                var reg = opcode & 7;
                if (!IsDataAlterableEffectiveAddress(mode, reg))
                {
                    RaiseException(4, instructionPc, 34);
                    return true;
                }

                if (_useM68020BriefIndexedAddressing && !State.GetFlag(M68kCpuState.Supervisor))
                {
                    RaiseException(8, instructionPc, 34);
                    return true;
                }

                var ea = ResolveEa(mode, reg, M68kOperandSize.Word, write: true);
                if (mode == 3 && (ea.Address & 1) != 0)
                {
                    SetAddressRegister(reg, State.A[reg] + AddressIncrement(reg, M68kOperandSize.Word));
                }

                _addressErrorIsWriteOverride = false;
                if (!ea.IsRegister && (ea.Address & 1) != 0)
                {
                    AddInstructionCycles(GetMoveFromSrWriteFaultCycles(mode, reg));
                }

                ea.Write(State.StatusRegister);
                AddInstructionCycles(GetMoveFromSrCycles(mode, reg));
                return true;
            }

            if ((opcode & 0xFFC0) == 0x42C0 && Has68010SystemInstructions)
            {
                var mode = (opcode >> 3) & 7;
                var register = opcode & 7;
                if (!IsDataAlterableEffectiveAddress(mode, register))
                {
                    RaiseException(4, instructionPc, 34);
                    return true;
                }
                var ea = ResolveEa(mode, register, M68kOperandSize.Word, write: true);
                ea.Write((uint)(State.StatusRegister & 0xFF));
                AddInstructionCycles(GetMoveFromSrCycles(mode, register));
                return true;
            }

            if ((opcode & 0xFFC0) == 0x44C0)
            {
                var mode = (opcode >> 3) & 7;
                var reg = opcode & 7;
                if (!IsDataReadableEffectiveAddress(mode, reg))
                {
                    RaiseException(4, instructionPc, 34);
                    return true;
                }

                var ea = ResolveEa(
                    mode,
                    reg,
                    M68kOperandSize.Word,
                    completeWordPostIncrementBeforeRead: true);
                if (!ea.IsRegister && (ea.Address & 1) != 0)
                {
                    AddInstructionCycles(4);
                }

                CompleteMoveToCcr((ushort)ea.Read(), 12 + (ea.IsRegister ? 0 : ea.EaCycles));
                return true;
            }

            if ((opcode & 0xFFC0) == 0x46C0)
            {
                var mode = (opcode >> 3) & 7;
                var reg = opcode & 7;
                if (!IsDataReadableEffectiveAddress(mode, reg))
                {
                    RaiseException(4, instructionPc, 34);
                    return true;
                }

                if (!State.GetFlag(M68kCpuState.Supervisor))
                {
                    RaiseException(8, instructionPc, 34);
                    return true;
                }

                var ea = ResolveEa(
                    mode,
                    reg,
                    M68kOperandSize.Word,
                    completeWordPostIncrementBeforeRead: true);
                if (!ea.IsRegister && (ea.Address & 1) != 0)
                {
                    AddInstructionCycles(4);
                }

                State.StatusRegister = (ushort)ea.Read();
                AddInstructionCycles(12 + (ea.IsRegister ? 0 : ea.EaCycles));
                return true;
            }

            if ((opcode & 0xFFF8) == 0x4E50)
            {
                var reg = opcode & 7;
                // LINK A7 saves the original stack pointer.
                var savedFrame = State.A[reg];
                if (_useM68020BriefIndexedAddressing)
                    PushLong(savedFrame);
                else
                    SampleM68000IplAtCurrentBusPhase(immediate: true);

                var displacement = unchecked((short)FetchWord());
                if (!_useM68020BriefIndexedAddressing)
                    PushLongHighWordFirst(savedFrame);
                SetAddressRegister(reg, State.A[7]);
                State.SetActiveStackPointer((uint)(State.A[7] + displacement));
                if (!_useM68020BriefIndexedAddressing)
                    CommitRequiredSequentialFinalPrefetch();
                AddInstructionCycles(16);
                return true;
            }

            if ((opcode & 0xFFF0) == 0x4E40)
            {
                RaiseException(32 + (opcode & 0x0F), State.ProgramCounter, 34);
                return true;
            }

            if ((opcode & 0xFFF8) == 0x4E58)
            {
                var reg = opcode & 7;
                var frame = State.A[reg];
                if (!_useM68020BriefIndexedAddressing)
                    SampleM68000IplAtCurrentBusPhase(immediate: true);
                if ((frame & 1) != 0)
                {
                    AddInstructionCycles(8);
                    _dataAccessStackedProgramCounter = State.ProgramCounter + 2;
                    ThrowOddAddressAccess(frame, isWrite: false, M68kBusAccessKind.CpuDataRead,
                        useDataAccessStackedProgramCounter: true);
                }

                var savedFrame = ReadLong(frame, splitLongword: !_useM68020BriefIndexedAddressing);
                State.SetActiveStackPointer(unchecked(frame + 4));
                SetAddressRegister(reg, savedFrame);
                if (!_useM68020BriefIndexedAddressing)
                    CommitRequiredSequentialFinalPrefetch();
                AddInstructionCycles(12);
                return true;
            }

            if ((opcode & 0xFB80) == 0x4880 &&
                IsMovemEffectiveAddress((opcode & 0x0400) != 0, (opcode >> 3) & 7, opcode & 7))
            {
                DecodeMovem(opcode);
                return true;
            }

            if ((opcode & 0xFFF8) == 0x4840)
            {
                var reg = opcode & 7;
                var value = State.D[reg];
                State.D[reg] = (value << 16) | ((value >> 16) & 0xFFFF);
                State.SetNegativeZeroLong(State.D[reg]);
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
                if (!UsesFormatWordExceptionFrames)
                    SampleM68000IplAtQueuedOpcode();
                AddInstructionCycles(4);
                return true;
            }

            if ((opcode & 0xFFC0) == 0x4840)
            {
                var mode = (opcode >> 3) & 7;
                var reg = opcode & 7;
                if (!IsControlEffectiveAddress(mode, reg))
                {
                    RaiseException(4, instructionPc, 34);
                    return true;
                }

                if (_useM68020BriefIndexedAddressing)
                    PushLong(ResolveEa(mode, reg, M68kOperandSize.Long, addressOnly: true).Address);
                else
                    ExecuteM68000Pea(mode, reg);
                AddInstructionCycles(GetPeaCycles(mode, reg));
                return true;
            }

            if ((opcode & 0xFFF8) == 0x4880)
            {
                var reg = opcode & 7;
                var value = M68kCpuState.SignExtend(State.D[reg] & 0xFF, M68kOperandSize.Byte) & 0xFFFF;
                State.D[reg] = (State.D[reg] & 0xFFFF_0000) | value;
                State.SetNegativeZero(value, M68kOperandSize.Word);
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
                if (!UsesFormatWordExceptionFrames)
                    SampleM68000IplAtQueuedOpcode();
                AddInstructionCycles(4);
                return true;
            }

            if ((opcode & 0xFFF8) == 0x48C0)
            {
                var reg = opcode & 7;
                var value = M68kCpuState.SignExtend(State.D[reg] & 0xFFFF, M68kOperandSize.Word);
                State.D[reg] = value;
                State.SetNegativeZeroLong(value);
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
                if (!UsesFormatWordExceptionFrames)
                    SampleM68000IplAtQueuedOpcode();
                AddInstructionCycles(4);
                return true;
            }

            if ((opcode & 0xF1C0) == 0x41C0)
            {
                var addressRegister = (opcode >> 9) & 7;
                var mode = (opcode >> 3) & 7;
                var register = opcode & 7;
                if (!IsControlEffectiveAddress(mode, register))
                {
                    RaiseException(4, instructionPc, 34);
                    return true;
                }

                if ((mode == 6 || (mode == 7 && register == 3)) &&
                    _m68000BusCycleTiming is { } busTiming && !UsesFormatWordExceptionFrames)
                {
                    var ea = ResolveEaWithoutPrefetchTopUp(mode, register, M68kOperandSize.Long, addressOnly: true);
                    // The MC68000 splits the index calculation around the opcode refill.
                    AdvanceM68000InternalCyclesAfterBusTransfer(busTiming, 2);
                    TopUpPrefetchOne();
                    AdvanceM68000InternalCyclesAfterBusTransfer(busTiming, 2);
                    SetAddressRegister(addressRegister, ea.Address);
                    SampleM68000IplBeforeSequentialRefill();
                    CommitRequiredSequentialFinalPrefetch(requireTransferRetirementEdge: true);
                }
                else
                {
                    var ea = ResolveEa(mode, register, M68kOperandSize.Long, addressOnly: true);
                    SetAddressRegister(addressRegister, ea.Address);
                    SampleM68000IplAtQueuedOpcode();
                    CommitRequiredSequentialFinalPrefetch();
                }
                AddInstructionCycles(GetLeaCycles(mode, register));
                return true;
            }

            if ((opcode & 0xFFF8) == 0x4E90)
            {
                var target = State.A[opcode & 7];
                AddInstructionCycles(GetJmpCycles(2, opcode & 7));
                JumpToSubroutine(target, State.ProgramCounter, prefetchBeforeStackWrite: true);
                AddInstructionCycles(16);
                return true;
            }

            if ((opcode & 0xFFC0) == 0x4E80)
            {
                var mode = (opcode >> 3) & 7;
                var reg = opcode & 7;
                if (!IsControlEffectiveAddress(mode, reg))
                {
                    RaiseException(4, instructionPc, 34);
                    return true;
                }

                var absoluteLong = mode == 7 && reg == 1;
                var prefetchBeforeStackWrite = !UsesFormatWordExceptionFrames &&
                    (!_useM68020BriefIndexedAddressing || absoluteLong);
                var ea = prefetchBeforeStackWrite
                    ? ResolveEaWithoutPrefetchTopUp(mode, reg, M68kOperandSize.Long, addressOnly: true)
                    : ResolveEa(mode, reg, M68kOperandSize.Long, addressOnly: true);
                var jumpCycles = GetJmpCycles(mode, reg);
                AddInstructionCycles(jumpCycles);
                // Absolute long spends the extra cycles fetching its second extension word.
                var internalCycles = prefetchBeforeStackWrite && !absoluteLong ? jumpCycles - 8 : 0;
                JumpToSubroutine(ea.Address, State.ProgramCounter, prefetchBeforeStackWrite, internalCycles);
                AddInstructionCycles(GetJsrCycles(mode, reg));
                return true;
            }

            if ((opcode & 0xFFC0) == 0x4EC0)
            {
                var targetStackedProgramCounter = State.ProgramCounter;
                var mode = (opcode >> 3) & 7;
                var reg = opcode & 7;
                if (!IsControlEffectiveAddress(mode, reg))
                {
                    RaiseException(4, instructionPc, 34);
                    return true;
                }

                var busTiming = _m68000BusCycleTiming;
                var timedM68000 = busTiming is not null && !UsesFormatWordExceptionFrames &&
                    !_useM68020BriefIndexedAddressing;
                var timedAbsoluteLongJump = timedM68000 && mode == 7 && reg == 1;
                var timedIndexedJump = timedM68000 && (mode == 6 || (mode == 7 && reg == 3));
                var ea = timedAbsoluteLongJump || timedIndexedJump
                    ? ResolveEaWithoutPrefetchTopUp(mode, reg, M68kOperandSize.Long, addressOnly: true)
                    : ResolveEa(mode, reg, M68kOperandSize.Long, addressOnly: true);
                var jumpCycles = GetJmpCycles(mode, reg);
                if (timedIndexedJump)
                {
                    // The queued index extension is followed by six internal
                    // clocks, then the two target fetches.
                    AdvanceM68000InternalCyclesAfterBusTransfer(busTiming!, jumpCycles - 8);
                }
                if (timedAbsoluteLongJump)
                {
                    // The low target word supplies the last extension. Poll
                    // IPL on that transfer before refilling at the jump target.
                    SampleM68000IplAtCurrentBusPhase(immediate: true);
                }
                AddInstructionCycles(jumpCycles);
                var targetQueueReady = BranchTo(
                    ea.Address, targetStackedProgramCounter, sampleIplAfterOpcode: timedIndexedJump);
                if (timedAbsoluteLongJump || timedIndexedJump)
                {
                    _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, targetQueueReady);
                    _exceptionEntryNotBeforeCycle = Math.Max(_exceptionEntryNotBeforeCycle, targetQueueReady);
                }
                return true;
            }

            if ((opcode & 0xFFC0) == 0x4800)
            {
                var mode = (opcode >> 3) & 7;
                var reg = opcode & 7;
                if (mode == 1 || (mode == 7 && reg >= 2))
                {
                    RaiseException(4, instructionPc, 34);
                    return true;
                }

                var ea = ResolveEa(mode, reg, M68kOperandSize.Byte, write: true);
                var extend = State.GetFlag(M68kCpuState.Extend) ? 1 : 0;
                var result = M68kIntegerSemantics.SubtractBcdByte(
                    0,
                    (byte)ea.Read(),
                    extend,
                    out var carry,
                    out var overflow);
                ea.Write(result);
                SetBcdFlags(result, carry, overflow);
                AddInstructionCycles(ea.IsRegister ? 6 : 8 + ea.EaCycles);
                return true;
            }

            var unary = opcode & 0xFF00;
            if ((opcode & 0xFFC0) == 0x4AC0)
            {
                var mode = (opcode >> 3) & 7;
                var reg = opcode & 7;
                if (!IsDataAlterableEffectiveAddress(mode, reg))
                {
                    RaiseException(4, instructionPc, 34);
                    return true;
                }

                var ea = ResolveEa(mode, reg, M68kOperandSize.Byte, write: true);
                var value = ea.Read();
                State.SetNegativeZero(value, M68kOperandSize.Byte);
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
                if (ea.IsRegister)
                {
                    ea.Write(value | 0x80);
                }
                else
                {
                    WriteTasByte(ea.Address, (byte)(value | 0x80));
                    if (mode == 3)
                    {
                        SetAddressRegister(reg, State.A[reg] + AddressIncrement(reg, M68kOperandSize.Byte));
                    }
                }

                AddInstructionCycles(ea.IsRegister ? 4 : 10 + GetByteWordEaOperandCycles(mode, reg));
                return true;
            }

            if (unary is 0x4000 or 0x4200 or 0x4400 or 0x4600 or 0x4A00)
            {
                return ExecuteLine4Unary(opcode, instructionPc, unary);
            }

            if ((opcode & 0xF1C0) == 0x4180)
            {
                var dataRegister = (opcode >> 9) & 7;
                var mode = (opcode >> 3) & 7;
                if (mode == 1)
                {
                    RaiseException(4, instructionPc, 34);
                    return true;
                }

                var ea = ResolveEa(
                    mode,
                    opcode & 7,
                    M68kOperandSize.Word,
                    completeWordPostIncrementBeforeRead: true);
                if (!ea.IsRegister)
                {
                    AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
                }

                var upperBound = (short)(ushort)ea.Read();
                var value = (short)(ushort)(State.D[dataRegister] & 0xFFFF);
                var status = (ushort)(State.StatusRegister &
                    unchecked((ushort)~(M68kCpuState.Negative | M68kCpuState.Zero | M68kCpuState.Overflow | M68kCpuState.Carry)));
                State.StatusRegister = status;
                var trapCycles = 38 + (ea.IsRegister ? 0 : ea.EaCycles);
                if (value < 0)
                {
                    State.StatusRegister = (ushort)(status | M68kCpuState.Negative);
                    RaiseException(6, State.ProgramCounter, trapCycles + GetChkLowerBoundTrapExtraCycles(value, upperBound));
                }
                else if (value > upperBound)
                {
                    RaiseException(6, State.ProgramCounter, trapCycles);
                }
                else
                {
                    AddInstructionCycles(10 + (ea.IsRegister ? 0 : ea.EaCycles));
                }

                return true;
            }

            _ = instructionPc;
            return false;
        }

        private bool DecodeLine5(ushort opcode)
        {
            if ((opcode & 0xF0F8) == 0x50C8)
            {
                var condition = (opcode >> 8) & 0x0F;
                var reg = opcode & 7;
                var branchBase = State.ProgramCounter;
                var conditionTrue = CheckCondition(condition);
                AddPendingInternalCycles(conditionTrue ? 4 : 2);
                _consumeWithoutPrefetch = !conditionTrue;
                var displacement = unchecked((short)FetchWord());
                _consumeWithoutPrefetch = false;
                if (!conditionTrue)
                {
                    var counter = (ushort)((State.D[reg] & 0xFFFF) - 1);
                    var target = unchecked((uint)(branchBase + displacement));
                    if (counter != 0xFFFF)
                    {
                        if (_instructionFrequency.Enabled)
                        {
                            _instructionFrequency.RecordTakenBranch(State.LastInstructionProgramCounter, opcode, target, 4);
                        }

                        AddInstructionCycles(10);
                        TransitionTakenDbccTarget(target, State.ProgramCounter);
                        State.D[reg] = (State.D[reg] & 0xFFFF_0000) | counter;
                    }
                    else
                    {
                        State.D[reg] = (State.D[reg] & 0xFFFF_0000) | counter;
                        AddInstructionCycles(14);
                        CompleteExpiredDbccRefill(target, State.ProgramCounter);
                    }
                }
                else
                {
                    CompleteTrueDbccFallthrough();
                }

                return true;
            }

            if ((opcode & 0xF0C0) == 0x50C0)
            {
                // On 000/010 these later TRAPcc words are invalid Scc EAs.
                // Reject before extension consumption or destination effects.
                if (((opcode >> 3) & 7) == 7 && (opcode & 7) > 1) return false;
                var condition = (opcode >> 8) & 0x0F;
                var conditionEa = ResolveEa((opcode >> 3) & 7, opcode & 7, M68kOperandSize.Byte, write: true);
                var conditionTrue = CheckCondition(condition);
                conditionEa.Write(conditionTrue ? 0xFFu : 0u);
                AddInstructionCycles(conditionEa.IsRegister ? conditionTrue ? 6 : 4 : 8 + conditionEa.EaCycles);
                return true;
            }

            if ((opcode & 0xF000) != 0x5000)
            {
                return false;
            }

            var sizeCode = (opcode >> 6) & 3;
            if (sizeCode == 3)
            {
                return false;
            }

            var size = sizeCode switch
            {
                0 => M68kOperandSize.Byte,
                1 => M68kOperandSize.Word,
                _ => M68kOperandSize.Long
            };
            var count = (opcode >> 9) & 7;
            if (count == 0)
            {
                count = 8;
            }

            var subtract = (opcode & 0x0100) != 0;
            var mode = (opcode >> 3) & 7;
            if (mode <= 1)
            {
                if (mode == 1 && size == M68kOperandSize.Byte)
                {
                    RaiseException(4, State.LastInstructionProgramCounter, 34);
                    return true;
                }

                CompleteRegisterQuickArithmetic(
                    ExecuteQuickRegisterOperation((uint)count, size, mode, opcode & 7, subtract));
                return true;
            }

            if (!IsDataAlterableEffectiveAddress(mode, opcode & 7))
            {
                RaiseException(4, State.LastInstructionProgramCounter, 34);
                return true;
            }

            var timedLongReadModifyWrite = PrepareM68000LongMemoryOperand(mode, opcode & 7, size);
            var addressErrorStackedProgramCounterOffset = size == M68kOperandSize.Long &&
                mode is 4 or 5 or 6
                    ? -2
                    : 0;
            var ea = ResolveEa(
                mode,
                opcode & 7,
                size,
                write: true,
                completeWordPostIncrementBeforeRead: true,
                addressErrorStackedProgramCounterOffset: addressErrorStackedProgramCounterOffset);
            if (size == M68kOperandSize.Long && mode == 4)
            {
                SetAddressRegister(opcode & 7, ea.Address);
            }

            if (mode != 0 && size != M68kOperandSize.Long)
            {
                AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
            }

            var old = timedLongReadModifyWrite ? ea.ReadLongWithIplSampleBetweenWords(immediateIpl: true) : ea.Read();
            var result = subtract
                ? Subtract(old, (uint)count, size, setExtend: true)
                : Add(old, (uint)count, size, setExtend: true);
            if (mode != 0 && !UsesFormatWordExceptionFrames)
            {
                PrefetchFallthroughBeforeMemoryWriteback();
            }

            ea.Write(result, readModifyWrite: true);
            AddInstructionCycles(GetAddqSubqCycles(mode, opcode & 7, size));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetCompareByteFlags(uint destination, uint source)
        {
            destination &= 0xFF;
            source &= 0xFF;
            var result = (destination - source) & 0xFF;
            State.SetNegativeZero(result, M68kOperandSize.Byte);
            State.SetFlag(
                M68kCpuState.Overflow,
                ((destination ^ source) & (destination ^ result) & 0x80) != 0);
            State.SetFlag(M68kCpuState.Carry, source > destination);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryDecodeImmediateBtst(ushort opcode)
        {
            var mode = (opcode >> 3) & 7;
            var reg = opcode & 7;
            if (!IsValidImmediateBtstEa(mode, reg))
            {
                return false;
            }

            if (mode == 0)
            {
                ExecuteM68000ImmediateRegisterBtst(reg);
                return true;
            }

            var bit = FetchWord() & 31;
            if (mode == 7 && reg == 1)
            {
                var address = FetchLong();
                var absoluteMaskedBit = bit & 7;
                SampleM68000IplAtCurrentBusPhase(immediate: !UsesFormatWordExceptionFrames);
                var absoluteValue = ReadByte(address);
                State.SetFlag(M68kCpuState.Zero, (absoluteValue & (1u << absoluteMaskedBit)) == 0);
                if (!_useM68020BriefIndexedAddressing)
                    CommitRequiredSequentialFinalPrefetch();
                AddInstructionCycles(GetImmediateBtstCycles(mode, reg));
                return true;
            }

            ChargeM68000IndexedBtstAddressCycles(mode, reg);
            var bitEa = ResolveEa(mode, reg, M68kOperandSize.Byte);
            SampleM68000IplAtCurrentBusPhase(immediate: !UsesFormatWordExceptionFrames);
            var value = bitEa.Read();
            var maskedBit = bit & 7;
            State.SetFlag(M68kCpuState.Zero, (value & (1u << maskedBit)) == 0);
            if (!_useM68020BriefIndexedAddressing)
                CommitRequiredSequentialFinalPrefetch();
            AddInstructionCycles(GetImmediateBtstCycles(mode, reg));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ChargeM68000IndexedBtstAddressCycles(int mode, int register)
        {
            // The 68000 spends the indexed address cycles before the index extension refills the queue.
            if ((mode == 6 || (mode == 7 && register == 3)) &&
                _m68000BusCycleTiming is { } busTiming && !UsesFormatWordExceptionFrames)
            {
                AdvanceM68000InternalCyclesAfterBusTransfer(busTiming, 2);
            }
        }

        private static bool IsValidImmediateBtstEa(int mode, int reg)
        {
            return mode switch
            {
                0 => true,
                2 or 3 or 4 or 5 or 6 => true,
                7 => reg <= 3,
                _ => false
            };
        }

        private static int GetImmediateBtstCycles(int mode, int reg)
        {
            return mode == 0 ? 10 : 8 + GetByteWordEaOperandCycles(mode, reg);
        }

        private static int GetImmediateBitChangeCycles(int operation, int mode, int reg, int bit)
        {
            if (mode != 0)
            {
                return 12 + GetByteWordEaOperandCycles(mode, reg);
            }

            var baseCycles = operation == 2 ? 12 : 10;
            return bit >= 16 ? baseCycles + 2 : baseCycles;
        }

        private static int GetDynamicBtstCycles(int mode, int reg)
        {
            return mode == 0 ? 6 : 4 + GetByteWordEaOperandCycles(mode, reg);
        }

        private static int GetDynamicBitChangeCycles(int operation, int mode, int reg, uint bit)
        {
            if (mode != 0)
            {
                return 8 + GetByteWordEaOperandCycles(mode, reg);
            }

            var baseCycles = operation == 2 ? 8 : 6;
            return bit >= 16 ? baseCycles + 2 : baseCycles;
        }

        private static int GetCmpiCycles(M68kOperandSize size, int mode, int reg)
        {
            if (mode == 0)
            {
                return size == M68kOperandSize.Long ? 14 : 8;
            }

            var eaCycles = GetEaOperandCycles(mode, reg, size);
            return (size == M68kOperandSize.Long ? 12 : 8) + eaCycles;
        }

        private static int GetImmediateAluCycles(int mode, int reg, M68kOperandSize size)
        {
            if (mode == 0)
            {
                return size == M68kOperandSize.Long ? 16 : 8;
            }

            var baseCycles = size == M68kOperandSize.Long ? 20 : 12;
            return baseCycles + GetEaOperandCycles(mode, reg, size);
        }

        private static int GetAluEaToDataCycles(int mode, int reg, M68kOperandSize size)
        {
            if (mode == 0)
            {
                return size == M68kOperandSize.Long ? 8 : 4;
            }

            if (mode == 1)
            {
                return size == M68kOperandSize.Long ? 8 : 4;
            }

            if (mode == 7 && reg == 4 && size == M68kOperandSize.Long)
            {
                return 16;
            }

            var baseCycles = size == M68kOperandSize.Long ? 6 : 4;
            return baseCycles + GetEaOperandCycles(mode, reg, size);
        }

        private static int GetCompareCycles(int mode, int reg, M68kOperandSize size)
        {
            if (mode is 0 or 1)
            {
                return size == M68kOperandSize.Long ? 6 : 4;
            }

            var baseCycles = size == M68kOperandSize.Long ? 6 : 4;
            return baseCycles + GetEaOperandCycles(mode, reg, size);
        }

        private static int GetAluDataToEaCycles(int mode, int reg, M68kOperandSize size)
        {
            if (mode == 0)
            {
                return size == M68kOperandSize.Long ? 8 : 4;
            }

            var baseCycles = size == M68kOperandSize.Long ? 12 : 8;
            return baseCycles + GetEaOperandCycles(mode, reg, size);
        }

        private static int GetAddqSubqCycles(int mode, int reg, M68kOperandSize size)
        {
            if (mode == 0)
            {
                return size == M68kOperandSize.Long ? 8 : 4;
            }

            if (mode == 1)
            {
                return 8;
            }

            var baseCycles = size == M68kOperandSize.Long ? 12 : 8;
            return baseCycles + GetEaOperandCycles(mode, reg, size);
        }

        private static int GetAddressArithmeticCycles(
            int sourceMode,
            int sourceRegister,
            bool sourceIsRegister,
            int sourceEaCycles,
            M68kOperandSize size)
        {
            if (sourceMode == 7 && sourceRegister == 4)
            {
                return size == M68kOperandSize.Long ? 16 : 12;
            }

            if (sourceIsRegister)
            {
                return 8;
            }

            return (size == M68kOperandSize.Long ? 6 : 8) + sourceEaCycles;
        }

        private static int GetCompareAddressCycles(
            int sourceMode,
            int sourceRegister,
            bool sourceIsRegister,
            int sourceEaCycles,
            M68kOperandSize size)
        {
            if (sourceIsRegister)
            {
                return 6;
            }

            if (sourceMode == 7 && sourceRegister == 4)
            {
                return size == M68kOperandSize.Long ? 14 : 10;
            }

            return 6 + sourceEaCycles;
        }

        private static int GetUnaryCycles(int operation, int mode, int reg, M68kOperandSize size)
        {
            if (mode == 0)
            {
                return operation == 0x4A00 || size != M68kOperandSize.Long ? 4 : 6;
            }

            var baseCycles = operation == 0x4A00
                ? 4
                : size == M68kOperandSize.Long ? 12 : 8;
            return baseCycles + GetEaOperandCycles(mode, reg, size);
        }

        /// <summary>
        /// Executes CLR, NEGX, NEG, NOT, or TST against a data register.
        /// Register-direct needs no effective-address operand: there is no
        /// extension word, no bus access, no register side effect, and no
        /// odd-address fault to account for. Shared by the scalar decoder, the
        /// planned dispatch, and the fixed-plan batch so all three agree by
        /// construction.
        /// </summary>
        /// <param name="operation">The line-4 unary group, masked with 0xFF00.</param>
        /// <param name="register">The data register operand.</param>
        /// <param name="size">The operand size.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteDataRegisterUnaryOperation(
            int operation,
            int register,
            M68kOperandSize size)
        {
            if (operation == 0x4200 && size == M68kOperandSize.Long &&
                _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames)
            {
                // MC68000 refills IRC before its two internal clear clocks.
                CompleteM68000PrefetchWithInternalTail(6, 2, sampleIplBeforeFetch: true);
            }
            else if (operation == 0x4600 && size == M68kOperandSize.Byte &&
                _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames &&
                !_useM68020BriefIndexedAddressing)
            {
                // A contended successor refill does not move NOT.B's IPL poll.
                SampleM68000IplBeforeSequentialRefill(immediate: true);
            }

            ExecuteDataRegisterUnaryOperationWithoutCycles(operation, register, size);
            AddInstructionCycles(GetDataRegisterUnaryCycles(operation, size));
        }

        /// <summary>
        /// The register and condition-code effect of <see cref="ExecuteDataRegisterUnaryOperation"/>
        /// without charging retirement cycles, for callers that account cycles
        /// through the fixed-plan batch context instead.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteDataRegisterUnaryOperationWithoutCycles(
            int operation,
            int register,
            M68kOperandSize size)
        {
            var mask = M68kCpuState.Mask(size);
            var current = State.D[register] & mask;
            switch (operation)
            {
                case 0x4000:
                    WriteDataRegister(register, SubtractWithExtend(0, current, size) & mask, size);
                    break;
                case 0x4200:
                    WriteDataRegister(register, 0, size);
                    State.SetSizedLogicFlags(0, size);
                    break;
                case 0x4400:
                    WriteDataRegister(register, Subtract(0, current, size, setExtend: true) & mask, size);
                    break;
                case 0x4600:
                {
                    var inverted = (~current) & mask;
                    WriteDataRegister(register, inverted, size);
                    State.SetSizedLogicFlags(inverted, size);
                    break;
                }
                default:
                    State.SetSizedLogicFlags(current, size);
                    break;
            }
        }

        /// <summary>
        /// MC68000 retirement cycles for a register-direct line-4 unary form:
        /// four cycles, except CLR/NEGX/NEG/NOT with a long operand, which take
        /// six. Matches <see cref="GetUnaryCycles"/> with mode zero.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int GetDataRegisterUnaryCycles(int operation, M68kOperandSize size)
            => operation == 0x4A00 || size != M68kOperandSize.Long ? 4 : 6;

        /// <summary>
        /// Executes the line-4 unary group (NEGX, CLR, NEG, NOT, TST).
        /// </summary>
        private bool ExecuteLine4Unary(ushort opcode, uint instructionPc, int unary)
        {
            var size = DecodeImmediateSize(opcode);
            if (size == 0)
            {
                RaiseException(4, instructionPc, 34);
                return true;
            }

            var mode = (opcode >> 3) & 7;
            var reg = opcode & 7;
            if (mode == 0)
            {
                ExecuteDataRegisterUnaryOperation(unary, reg, size);
                return true;
            }

            if (!IsDataAlterableEffectiveAddress(mode, reg))
            {
                RaiseException(4, instructionPc, 34);
                return true;
            }

            var clearWithoutRead = unary == 0x4200 &&
                (typeof(TBus) == typeof(M68010AddressMaskedBus) || _useM68020BriefIndexedAddressing);
            var writesEffectiveAddress = unary != 0x4A00;
            var prefetchBeforeWriteback = writesEffectiveAddress &&
                _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames;
            var timedAbsoluteWordClear = unary == 0x4200 &&
                size == M68kOperandSize.Word && mode == 7 && reg == 1 && prefetchBeforeWriteback;
            var timedLongReadModifyWrite = writesEffectiveAddress && PrepareM68000LongMemoryOperand(mode, reg, size);
            var timedAbsoluteTest = unary == 0x4A00 && size is M68kOperandSize.Byte or M68kOperandSize.Word &&
                mode == 7 && reg == 1 && _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames;
            var timedAbsoluteByteTest = timedAbsoluteTest && size == M68kOperandSize.Byte;
            var timedMemoryTest = unary == 0x4A00 &&
                (size == M68kOperandSize.Word && mode is 2 or 3 or 5 ||
                 size == M68kOperandSize.Byte && mode == 5) &&
                _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames;
            var addressErrorStackedProgramCounterOffset = writesEffectiveAddress &&
                size == M68kOperandSize.Long &&
                mode is 4 or 5 or 6
                    ? -2
                    : 0;
            var ea = timedAbsoluteByteTest
                ? ResolveEaWithoutPrefetchTopUp(mode, reg, size)
                : ResolveEa(
                    mode,
                    reg,
                    size,
                    write: writesEffectiveAddress,
                    completeWordPostIncrementBeforeRead: !clearWithoutRead && size == M68kOperandSize.Word,
                    addressErrorStackedProgramCounterOffset: addressErrorStackedProgramCounterOffset);
            if (timedAbsoluteByteTest)
            {
                // Decode both address words and fetch the next opcode. The
                // tested byte is read before the successor queue refill.
                PrefetchFallthroughBeforeMemoryWriteback();
                SampleM68000IplAtCurrentBusPhase();
            }
            // 68010 CLR faults on the write. Its alignment check precedes An writeback.
            if (typeof(TBus) == typeof(M68010AddressMaskedBus) && clearWithoutRead &&
                size != M68kOperandSize.Byte && (ea.Address & 1) != 0)
            {
                if (mode == 4 && size == M68kOperandSize.Word)
                    SetAddressRegister(reg, ea.Address + 2);
                var faultAddress = size == M68kOperandSize.Long && mode >= 4 ? ea.Address + 2 : ea.Address;
                ThrowOddAddressAccess(faultAddress, isWrite: true, M68kBusAccessKind.CpuDataWrite);
            }
            if (writesEffectiveAddress && size == M68kOperandSize.Long && mode == 4)
            {
                SetAddressRegister(reg, ea.Address);
            }

            if (size != M68kOperandSize.Long && !ea.IsRegister)
            {
                AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
            }

            var isMemoryTstLong =
                unary == 0x4A00 && size == M68kOperandSize.Long;
            if (mode == 4 && !timedLongReadModifyWrite &&
                _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames)
            {
                // Form the decremented address before requesting the first operand word.
                AddPendingInternalCycles(2);
            }
            if (timedAbsoluteWordClear)
                SampleM68000IplAtQueuedOpcode();
            if (timedMemoryTest && (size == M68kOperandSize.Byte || (ea.Address & 1) == 0))
                SampleM68000IplAtCurrentBusPhase(immediate: true);

            var value = isMemoryTstLong || timedLongReadModifyWrite
                ? ea.ReadLongWithIplSampleBetweenWords(immediateIpl: timedLongReadModifyWrite)
                : clearWithoutRead ? 0u : ea.Read();
            switch (unary)
            {
                case 0x4000:
                    value = SubtractWithExtend(0, value, size);
                    break;
                case 0x4200:
                    value = 0;
                    break;
                case 0x4400:
                    value = Subtract(0, value, size, setExtend: true);
                    break;
                case 0x4600:
                    value = (~value) & M68kCpuState.Mask(size);
                    break;
                case 0x4A00:
                    State.SetSizedLogicFlags(value, size);
                    if (isMemoryTstLong || timedAbsoluteTest || timedMemoryTest)
                    {
                        // The tested operand and the successor refill both
                        // complete before the following instruction starts.
                        CommitRequiredSequentialFinalPrefetch(
                            requireTransferRetirementEdge: true);
                    }
                    break;
            }

            if (writesEffectiveAddress)
            {
                var setsLogicFlags = unary is 0x4200 or 0x4600;
                if (prefetchBeforeWriteback)
                {
                    if (setsLogicFlags) State.SetSizedLogicFlags(value, size);
                    // The MC68000 refills the queue between the operand read and writeback.
                    PrefetchFallthroughBeforeMemoryWriteback();
                }

                ea.Write(value, readModifyWrite: true);
                if (setsLogicFlags && !prefetchBeforeWriteback)
                {
                    State.SetSizedLogicFlags(value, size);
                }
            }

            AddInstructionCycles(GetUnaryCycles(unary, mode, reg, size));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteM68000ImmediateRegisterBtst(int register)
        {
            // Select the immediate word, then keep the bit-test clocks following the IRC refill.
            SampleM68000IplAtCurrentBusPhase(immediate: true);
            var bit = FetchWord() & 31;
            CompleteM68000PrefetchWithInternalTail(10, 2);
            State.SetFlag(M68kCpuState.Zero, (State.D[register] & (1u << bit)) == 0);
        }

        /// <summary>
        /// Applies BTST, BCHG, BCLR, or BSET to a data register. Register-direct
        /// bit operations are long-sized, need no effective-address operand, and
        /// perform no bus access, so the whole EA machinery is redundant.
        /// </summary>
        /// <param name="operation">0 = BTST, 1 = BCHG, 2 = BCLR, 3 = BSET.</param>
        /// <param name="register">The data register operand.</param>
        /// <param name="bit">The bit number, already reduced to 0..31.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteDataRegisterBitOperation(int operation, int register, int bit)
        {
            var mask = 1u << bit;
            var current = State.D[register];
            State.SetFlag(M68kCpuState.Zero, (current & mask) == 0);
            if (operation == 0)
            {
                return;
            }

            State.D[register] = operation switch
            {
                1 => current ^ mask,
                2 => current & ~mask,
                _ => current | mask
            };
        }

        private bool TryExecuteM68000MemoryBitModify(int operation, int mode, int register, uint bit, bool immediate)
        {
            if (operation == 0 || mode < 2 || _m68000BusCycleTiming is not { } busTiming || UsesFormatWordExceptionFrames)
                return false;

            if (mode is 4 or 6)
                AdvanceM68000InternalCyclesAfterBusTransfer(busTiming, 2);

            // Postincrement completes on the read. Write back to the original address.
            var destination = ResolveEa(mode, register, M68kOperandSize.Byte);
            if (mode == 4)
                SampleM68000IplBeforeSequentialRefill(immediate: true);
            else
                SampleM68000IplAtCurrentBusPhase(immediate: true);
            // BSET can see an IPL change while its operand read waits for the bus.
            var value = destination.ReadByte(sampleIplOnReadWait: operation == 3);
            CommitRequiredSequentialFinalPrefetch(requireTransferRetirementEdge: true);

            var mask = 1u << (int)(bit & 7);
            State.SetFlag(M68kCpuState.Zero, (value & mask) == 0);
            var modified = operation switch
            {
                1 => value ^ mask,
                2 => value & ~mask,
                _ => value | mask
            };
            var writeDelay = operation == 2 ? 2 : 0;
            if (writeDelay != 0)
                AdvanceM68000InternalCyclesAfterBusTransfer(busTiming, writeDelay);

            WriteByte(destination.Address, (byte)modified);
            var cycles = immediate
                ? GetImmediateBitChangeCycles(operation, mode, register, (int)bit)
                : GetDynamicBitChangeCycles(operation, mode, register, bit);
            AddInstructionCycles(cycles + writeDelay);
            return true;
        }

        private static bool IsDataAlterableEffectiveAddress(int mode, int reg)
            => mode switch
            {
                0 or 2 or 3 or 4 or 5 or 6 => true,
                7 => reg <= 1,
                _ => false
            };

        private static bool IsMemoryAlterableEffectiveAddress(int mode, int reg)
            => mode is 2 or 3 or 4 or 5 or 6 || (mode == 7 && reg <= 1);

        private static bool IsDataReadableEffectiveAddress(int mode, int reg)
            => mode switch
            {
                0 or 2 or 3 or 4 or 5 or 6 => true,
                1 => false,
                7 => reg <= 4,
                _ => false
            };

        private static bool IsArithmeticSourceEffectiveAddress(
            int line,
            M68kOperandSize size,
            int mode,
            int reg)
            => (line is 0x9 or 0xB or 0xD && size != M68kOperandSize.Byte && mode == 1) ||
                IsDataReadableEffectiveAddress(mode, reg);

        private static bool IsBitTestEffectiveAddress(int mode, int reg)
            => IsDataAlterableEffectiveAddress(mode, reg) || (mode == 7 && reg is 2 or 3);

        private static bool IsMovemEffectiveAddress(bool memoryToRegisters, int mode, int reg)
            => memoryToRegisters
                ? mode is 2 or 3 or 5 or 6 || (mode == 7 && reg <= 3)
                : mode is 2 or 4 or 5 or 6 || (mode == 7 && reg <= 1);

        private static bool IsControlEffectiveAddress(int mode, int reg)
            => mode is 2 or 5 or 6 || (mode == 7 && reg <= 3);

        private static int GetJmpCycles(int mode, int reg)
            => mode switch
            {
                2 => 8,
                5 => 10,
                6 => 14,
                7 => reg switch
                {
                    0 => 10,
                    1 => 12,
                    2 => 10,
                    3 => 14,
                    _ => throw new InvalidOperationException("Invalid JMP effective-address timing mode.")
                },
                _ => throw new InvalidOperationException("Invalid JMP effective-address timing mode.")
            };

        private static int GetJsrCycles(int mode, int reg)
            => mode == 2 ? 16 : GetJmpCycles(mode, reg) + 8;

        private void ExecuteM68000Pea(int mode, int register)
        {
            var indexed = mode == 6 || (mode == 7 && register == 3);
            var busTiming = _m68000BusCycleTiming;
            if (indexed && busTiming is not null)
            {
                AdvanceM68000InternalCyclesAfterBusTransfer(busTiming, 2);
                SampleM68000IplBeforeSequentialRefill(immediate: true);
            }

            var address = ResolveEa(mode, register, M68kOperandSize.Long, addressOnly: true).Address;
            if (mode == 7 && register is 0 or 1)
            {
                // Absolute PEA consumes its extension words before the push.
                PushLongHighWordFirst(address);
                SampleM68000IplAtCurrentBusPhase();
                CommitRequiredSequentialFinalPrefetch();
                return;
            }

            if (indexed && busTiming is not null)
                AdvanceM68000InternalCyclesAfterBusTransfer(busTiming, 2);
            else
                SampleM68000IplAtCurrentBusPhase(immediate: indexed);

            CommitRequiredSequentialFinalPrefetch();
            PushLongHighWordFirst(address);
        }

        private static int GetPeaCycles(int mode, int reg)
            => mode switch
            {
                2 => 12,
                5 => 16,
                6 => 20,
                7 => reg switch
                {
                    0 or 2 => 16,
                    1 or 3 => 20,
                    _ => throw new InvalidOperationException("Invalid PEA effective-address timing mode.")
                },
                _ => throw new InvalidOperationException("Invalid PEA effective-address timing mode.")
            };

        private static int GetLeaCycles(int mode, int reg)
            => mode switch
            {
                2 => 4,
                5 => 8,
                6 => 12,
                7 => reg switch
                {
                    0 or 2 => 8,
                    1 or 3 => 12,
                    _ => throw new InvalidOperationException("Invalid LEA effective-address timing mode.")
                },
                _ => throw new InvalidOperationException("Invalid LEA effective-address timing mode.")
            };

        private static int GetChkLowerBoundTrapExtraCycles(short value, short upperBound)
        {
            if (value > upperBound)
            {
                return 0;
            }

            var compareResult = value - upperBound;
            return compareResult is < short.MinValue or > short.MaxValue ? 0 : 2;
        }

        private static int GetEaOperandCycles(int mode, int reg, M68kOperandSize size)
        {
            return size == M68kOperandSize.Long
                ? GetLongEaOperandCycles(mode, reg)
                : GetByteWordEaOperandCycles(mode, reg);
        }

        private static int GetByteWordEaOperandCycles(int mode, int reg)
        {
            return mode switch
            {
                2 or 3 => 4,
                4 => 6,
                5 => 8,
                6 => 10,
                7 => reg switch
                {
                    0 or 2 => 8,
                    1 => 12,
                    3 => 10,
                    4 => 4,
                    _ => throw new InvalidOperationException("Invalid byte/word effective-address timing mode.")
                },
                _ => throw new InvalidOperationException("Invalid byte/word effective-address timing mode.")
            };
        }

        private static int GetLongEaOperandCycles(int mode, int reg)
        {
            return mode switch
            {
                2 or 3 => 8,
                4 => 10,
                5 => 12,
                6 => 14,
                7 => reg switch
                {
                    0 or 2 => 12,
                    1 => 16,
                    3 => 14,
                    4 => 8,
                    _ => throw new InvalidOperationException("Invalid long effective-address timing mode.")
                },
                _ => throw new InvalidOperationException("Invalid long effective-address timing mode.")
            };
        }

        private bool DecodeArithmetic(ushort opcode)
        {
            var line = opcode >> 12;
            if (line is not (0x8 or 0x9 or 0xB or 0xC or 0xD))
            {
                return false;
            }

            if ((line == 0x8 || line == 0xC) && DecodeBcdArithmetic(opcode))
            {
                return true;
            }

            var reg = (opcode >> 9) & 7;
            var opmode = (opcode >> 6) & 7;
            var mode = (opcode >> 3) & 7;
            var eaReg = opcode & 7;

            if (line == 0xC && DecodeExchange(opcode))
            {
                return true;
            }

            if ((line == 0x9 || line == 0xD) && opmode is 4 or 5 or 6 && mode is 0 or 1)
            {
                DecodeAddSubX(line == 0xD, opmode, mode, reg, eaReg);
                return true;
            }

            if (line == 0xB && DecodeCmpm(opcode))
            {
                return true;
            }

            if (line == 0xC && opmode is 3 or 7)
            {
                if (!IsDataReadableEffectiveAddress(mode, eaReg))
                {
                    RaiseException(4, State.LastInstructionProgramCounter, 34);
                    return true;
                }

                var signed = opmode == 7;
                var timedM68000 = _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames;
                if (timedM68000 && (mode is 4 or 6 || (mode == 7 && eaReg == 3)))
                {
                    // The two EA clocks precede the indexed refill or predecrement read.
                    AddPendingInternalCycles(2);
                }

                var timedDisplacement = !signed && mode == 5 && timedM68000;
                var sourceEa = timedDisplacement
                    ? ResolveEaWithoutPrefetchTopUp(mode, eaReg, M68kOperandSize.Word)
                    : ResolveEa(mode, eaReg, M68kOperandSize.Word, completeWordPostIncrementBeforeRead: true);
                if (timedDisplacement && _prefetchCount == 0)
                {
                    // Consuming the displacement fetches the next opcode.
                    // Refill the remaining slot after reading the operand.
                    PrefetchFallthroughBeforeMemoryWriteback();
                }
                if (!sourceEa.IsRegister)
                {
                    AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
                }

                var source = (ushort)sourceEa.Read();
                State.D[reg] = (uint)(signed
                    ? (short)State.D[reg] * (short)source
                    : (ushort)State.D[reg] * source);
                State.SetNegativeZeroLong(State.D[reg]);
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
                CompleteMultiply(sourceEa.EaCycles, source, signed);
                return true;
            }

            if (line == 0x8 && (opmode == 3 || opmode == 7))
            {
                if (!IsDataReadableEffectiveAddress(mode, eaReg))
                {
                    RaiseException(4, State.LastInstructionProgramCounter, 34);
                    return true;
                }

                if (_m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames &&
                    (mode is 4 or 6 || (mode == 7 && eaReg == 3)))
                {
                    AddPendingInternalCycles(2);
                }

                var sourceEa = ResolveEa(
                    mode,
                    eaReg,
                    M68kOperandSize.Word,
                    completeWordPostIncrementBeforeRead: true);
                if (!sourceEa.IsRegister)
                {
                    AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
                }

                var divisor = sourceEa.Read() & 0xFFFF;
                State.SetFlag(M68kCpuState.Carry, false);
                if (divisor == 0)
                {
                    RaiseException(5, State.ProgramCounter, 38);
                    return true;
                }

                var dividend = State.D[reg];
                uint quotient;
                uint remainder;
                if (opmode == 3)
                {
                    quotient = dividend / divisor;
                    remainder = dividend % divisor;
                    if ((quotient & 0xFFFF_0000) != 0)
                    {
                        State.SetFlag(M68kCpuState.Negative, true);
                        State.SetFlag(M68kCpuState.Zero, false);
                        State.SetFlag(M68kCpuState.Overflow, true);
                        State.SetFlag(M68kCpuState.Carry, false);
                    }
                    else
                    {
                        State.D[reg] = ((remainder & 0xFFFF) << 16) | (quotient & 0xFFFF);
                        State.SetNegativeZero(quotient, M68kOperandSize.Word);
                        State.SetFlag(M68kCpuState.Overflow, false);
                        State.SetFlag(M68kCpuState.Carry, false);
                    }
                }
                else
                {
                    var signedDivisor = unchecked((short)divisor);
                    var signedDividend = unchecked((int)dividend);
                    var signedQuotient = (long)signedDividend / signedDivisor;
                    var signedRemainder = (long)signedDividend % signedDivisor;
                    if (signedQuotient < short.MinValue || signedQuotient > short.MaxValue)
                    {
                        State.SetFlag(M68kCpuState.Negative, true);
                        State.SetFlag(M68kCpuState.Zero, false);
                        State.SetFlag(M68kCpuState.Overflow, true);
                        State.SetFlag(M68kCpuState.Carry, false);
                    }
                    else
                    {
                        quotient = unchecked((uint)(int)signedQuotient);
                        remainder = unchecked((uint)(int)signedRemainder);
                        State.D[reg] = ((remainder & 0xFFFF) << 16) | (quotient & 0xFFFF);
                        State.SetNegativeZero(quotient, M68kOperandSize.Word);
                        State.SetFlag(M68kCpuState.Overflow, false);
                        State.SetFlag(M68kCpuState.Carry, false);
                    }
                }

                CompleteWordDivide(sourceEa.EaCycles, dividend, (ushort)divisor, signed: opmode == 7);
                return true;
            }

            if ((line == 0x9 || line == 0xD || line == 0xB) && (opmode == 3 || opmode == 7))
            {
                var size = opmode == 3 ? M68kOperandSize.Word : M68kOperandSize.Long;
                var timedLongMemory = PrepareM68000LongMemoryOperand(mode, eaReg, size);
                var timedShortEa = PrepareM68000ShortSourceEaCalculation(mode, eaReg, size);
                uint value;
                bool sourceIsRegister;
                int sourceEaCycles;
                if (mode <= 1)
                {
                    // Register-direct source: no extension word, no bus access,
                    // and no effective-address cycles to add.
                    value = mode == 0
                        ? State.D[eaReg] & M68kCpuState.Mask(size)
                        : size == M68kOperandSize.Word
                            ? State.A[eaReg] & 0xFFFFu
                            : State.A[eaReg];
                    sourceIsRegister = true;
                    sourceEaCycles = 0;
                }
                else
                {
                    var ea = ResolveEa(mode, eaReg, size, completeWordPostIncrementBeforeRead: size == M68kOperandSize.Word);
                    if (size != M68kOperandSize.Long && !ea.IsRegister)
                    {
                        AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
                    }

                    value = ea.Read();
                    sourceIsRegister = ea.IsRegister;
                    sourceEaCycles = ea.EaCycles;
                }

                if (line == 0xB)
                {
                    var compareValue = size == M68kOperandSize.Word
                        ? M68kCpuState.SignExtend(value, M68kOperandSize.Word)
                        : value;
                    _ = Subtract(State.A[reg], compareValue, M68kOperandSize.Long, setExtend: false, storeResult: false);
                }
                else if (line == 0x9)
                {
                    SetAddressRegister(reg, State.A[reg] - M68kCpuState.SignExtend(value, size));
                }
                else
                {
                    SetAddressRegister(reg, State.A[reg] + M68kCpuState.SignExtend(value, size));
                }

                if (line == 0xB)
                {
                    var compareCycles = GetCompareAddressCycles(mode, eaReg, sourceIsRegister, sourceEaCycles, size);
                    if (timedLongMemory || timedShortEa)
                    {
                        CompleteM68000PrefetchWithInternalTail(compareCycles, 2);
                    }
                    else if ((sourceIsRegister || (mode == 7 && eaReg == 4)) &&
                        size == M68kOperandSize.Long && !UsesFormatWordExceptionFrames)
                    {
                        CompleteM68000PrefetchWithInternalTail(compareCycles, 2, sampleIplBeforeFetch: true);
                    }
                    else
                    {
                        AddInstructionCycles(compareCycles);
                    }
                }
                else
                {
                    var addressCycles = GetAddressArithmeticCycles(mode, eaReg, sourceIsRegister, sourceEaCycles, size);
                    if (!UsesFormatWordExceptionFrames &&
                        (sourceIsRegister || (mode == 7 && eaReg == 4) ||
                            (size == M68kOperandSize.Word && _m68000BusCycleTiming is not null && !_useM68020BriefIndexedAddressing)))
                    {
                        CompleteM68000PrefetchWithInternalTail(addressCycles, 4, sampleIplBeforeFetch: true);
                    }
                    else if (timedLongMemory)
                    {
                        CompleteM68000PrefetchWithInternalTail(addressCycles, 2);
                    }
                    else
                    {
                        AddInstructionCycles(addressCycles);
                    }
                }
                return true;
            }

            var operandSize = opmode switch
            {
                0 or 4 => M68kOperandSize.Byte,
                1 or 5 => M68kOperandSize.Word,
                2 or 6 => M68kOperandSize.Long,
                _ => (M68kOperandSize)0
            };
            if (operandSize == 0)
            {
                return false;
            }

            var registerToEa = opmode >= 4;
            if (line == 0xB)
            {
                registerToEa = true;
            }

            var writesEffectiveAddress = registerToEa && (line != 0xB || opmode >= 4);
            var validEffectiveAddress = writesEffectiveAddress
                ? line == 0xB
                    ? IsDataAlterableEffectiveAddress(mode, eaReg)
                    : IsMemoryAlterableEffectiveAddress(mode, eaReg)
                : IsArithmeticSourceEffectiveAddress(line, operandSize, mode, eaReg);
            if (!validEffectiveAddress)
            {
                RaiseException(4, State.LastInstructionProgramCounter, 34);
                return true;
            }

            var addressErrorStackedProgramCounterOffset = writesEffectiveAddress &&
                operandSize == M68kOperandSize.Long &&
                mode is 4 or 5 or 6
                    ? -2
                    : 0;
            var timedLongMemoryOperand = PrepareM68000LongMemoryOperand(mode, eaReg, operandSize);
            var timedWordMemoryAlu = HasM68000WordMemoryAluTiming(mode, eaReg, operandSize);
            var timedWordSource = timedWordMemoryAlu && !writesEffectiveAddress;
            var timedShortCompareOperand = line == 0xB && !writesEffectiveAddress && !timedWordMemoryAlu &&
                PrepareM68000ShortSourceEaCalculation(mode, eaReg, operandSize);
            var timedIndexedSource = !timedLongMemoryOperand && !timedWordSource && !writesEffectiveAddress && mode == 6 &&
                (line is 0x9 or 0xD || (line == 0x8 && operandSize == M68kOperandSize.Byte)) &&
                _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames;
            var timedLongReadModifyWrite = writesEffectiveAddress && timedLongMemoryOperand;
            var timedWordReadModifyWrite = timedWordMemoryAlu && writesEffectiveAddress;
            if (timedWordMemoryAlu && (mode is 4 or 6 || (mode == 7 && eaReg == 3)))
            {
                AdvanceM68000InternalCyclesAfterBusTransfer(_m68000BusCycleTiming!, 2);
            }
            var eaOperand = timedIndexedSource
                ? ResolveEaWithoutPrefetchTopUp(mode, eaReg, operandSize)
                : ResolveEa(
                    mode,
                    eaReg,
                    operandSize,
                    write: writesEffectiveAddress,
                    completeWordPostIncrementBeforeRead: operandSize == M68kOperandSize.Word,
                    addressErrorStackedProgramCounterOffset: addressErrorStackedProgramCounterOffset);
            if (timedIndexedSource)
            {
                // The index calculation precedes the extension's replacement fetch.
                AddPendingInternalCycles(2);
                TopUpPrefetchOne();
            }

            if (writesEffectiveAddress && operandSize == M68kOperandSize.Long && mode == 4)
            {
                SetAddressRegister(eaReg, eaOperand.Address);
            }

            if (operandSize != M68kOperandSize.Long && !eaOperand.IsRegister)
            {
                AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
            }

            var timedAbsoluteLongByteAdd = line == 0xD && opmode == 4 &&
                mode == 7 && eaReg == 1 && _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames;
            if (timedWordMemoryAlu && mode == 4 && (eaOperand.Address & 1) == 0)
                SampleM68000IplBeforeSequentialRefill(immediate: true);
            else if (timedAbsoluteLongByteAdd || (timedWordMemoryAlu && (eaOperand.Address & 1) == 0))
                SampleM68000IplAtCurrentBusPhase(immediate: true);

            var m68000AbsoluteLongCompare = !timedWordSource && line == 0xB && opmode is 0 or 1 &&
                mode == 7 && eaReg == 1 && !UsesFormatWordExceptionFrames;
            var postincrementAdd = !timedWordSource && !writesEffectiveAddress && IsM68000PostincrementAdd(line, mode, operandSize);
            var pcDisplacementWordAdd = !timedWordSource && line == 0xD && opmode == 1 &&
                mode == 7 && eaReg == 2 && !UsesFormatWordExceptionFrames;
            if (m68000AbsoluteLongCompare || pcDisplacementWordAdd)
                SampleM68000IplAtCurrentBusPhase(immediate: true);
            if (postincrementAdd)
                SampleM68000IplAtCurrentBusPhase();
            var eaValue = timedLongMemoryOperand && (writesEffectiveAddress || line != 0xB)
                ? eaOperand.ReadLongWithIplSampleBetweenWords(immediateIpl: true)
                : eaOperand.Read();
            if (mode == 7 && eaReg == 4 && !writesEffectiveAddress)
            {
                SampleM68000IplAtQueuedOpcode();
            }
            var regValue = State.D[reg] & M68kCpuState.Mask(operandSize);
            uint result;
            void WriteAluDestination(uint value)
            {
                if (timedWordReadModifyWrite || timedAbsoluteLongByteAdd)
                {
                    // Finish the successor refill before starting the writeback.
                    CommitRequiredSequentialFinalPrefetch(requireTransferRetirementEdge: true);
                }
                else if (timedLongReadModifyWrite)
                {
                    PrefetchFallthroughBeforeMemoryWriteback();
                }
                if (writesEffectiveAddress && operandSize == M68kOperandSize.Long && mode == 4)
                {
                    SetAddressRegister(eaReg, eaOperand.Address);
                }
                eaOperand.Write(value, readModifyWrite: true);
            }

            switch (line)
            {
                case 0x8:
                case 0xC:
                case 0xB when opmode >= 4:
                    result = line switch
                    {
                        0x8 => eaValue | regValue,
                        0xC => eaValue & regValue,
                        _ => eaValue ^ regValue
                    };
                    if (timedWordReadModifyWrite)
                        SetLogicFlags(result, operandSize);

                    if (registerToEa)
                    {
                        WriteAluDestination(result);
                    }
                    else
                    {
                        WriteDataRegister(reg, result, operandSize);
                    }

                    if (!timedWordReadModifyWrite)
                        SetLogicFlags(result, operandSize);
                    break;
                case 0x9:
                    if (registerToEa)
                    {
                        result = Subtract(eaValue, regValue, operandSize, setExtend: true);
                        WriteAluDestination(result);
                    }
                    else
                    {
                        result = Subtract(regValue, eaValue, operandSize, setExtend: true);
                        WriteDataRegister(reg, result, operandSize);
                    }

                    break;
                case 0xB:
                    _ = Subtract(regValue, eaValue, operandSize, setExtend: false, storeResult: false);
                    break;
                default:
                    if (registerToEa)
                    {
                        result = Add(eaValue, regValue, operandSize, setExtend: true);
                        WriteAluDestination(result);
                    }
                    else
                    {
                        result = Add(regValue, eaValue, operandSize, setExtend: true);
                        WriteDataRegister(reg, result, operandSize);
                    }

                    break;
            }

            if (timedWordSource)
            {
                CommitRequiredSequentialFinalPrefetch(requireTransferRetirementEdge: true);
            }
            else if (m68000AbsoluteLongCompare || timedShortCompareOperand ||
                postincrementAdd || pcDisplacementWordAdd ||
                (timedIndexedSource && operandSize != M68kOperandSize.Long) ||
                (!_useM68020BriefIndexedAddressing && mode == 7 && eaReg == 4 && !writesEffectiveAddress))
            {
                CommitRequiredSequentialFinalPrefetch();
            }
            else if (mode == 0 && operandSize != M68kOperandSize.Long)
            {
                SampleM68000IplAtQueuedOpcode();
            }

            var cycles = line == 0xB && opmode < 4
                ? GetCompareCycles(mode, eaReg, operandSize)
                : registerToEa
                    ? GetAluDataToEaCycles(mode, eaReg, operandSize)
                    : GetAluEaToDataCycles(mode, eaReg, operandSize);
            if (timedLongMemoryOperand && !writesEffectiveAddress)
            {
                CompleteM68000PrefetchWithInternalTail(cycles, 2);
            }
            else if ((line is 0x9 or 0xD) && opmode == 2 && mode is 0 or 1 && !UsesFormatWordExceptionFrames)
            {
                CompleteM68000PrefetchWithInternalTail(cycles, 4, sampleIplBeforeFetch: true);
            }
            else if ((line is 0x9 or 0xD) && opmode == 2 &&
                mode >= 2 && (mode != 7 || eaReg != 4))
            {
                CompleteM68000PrefetchWithInternalTail(cycles, 2);
            }
            else
            {
                AddInstructionCycles(cycles);
            }
            return true;
        }

        private bool DecodeBcdArithmetic(ushort opcode)
        {
            if ((opcode & 0xF1F0) is not (0x8100 or 0xC100))
            {
                return false;
            }

            var subtract = (opcode & 0xF000) == 0x8000;
            var sourceRegister = opcode & 7;
            var destinationRegister = (opcode >> 9) & 7;
            var memoryMode = (opcode & 0x0008) != 0;
            byte source;
            byte destination;
            uint destinationAddress = 0;

            if (memoryMode)
            {
                SetAddressRegister(sourceRegister, State.A[sourceRegister] - AddressIncrement(sourceRegister, M68kOperandSize.Byte));
                source = ReadByte(State.A[sourceRegister]);
                SetAddressRegister(destinationRegister, State.A[destinationRegister] - AddressIncrement(destinationRegister, M68kOperandSize.Byte));
                destinationAddress = State.A[destinationRegister];
                destination = ReadByte(destinationAddress);
            }
            else
            {
                source = (byte)State.D[sourceRegister];
                destination = (byte)State.D[destinationRegister];
            }

            var extend = State.GetFlag(M68kCpuState.Extend) ? 1 : 0;
            var overflow = false;
            var result = subtract
                ? M68kIntegerSemantics.SubtractBcdByte(destination, source, extend, out var carry, out overflow)
                : M68kIntegerSemantics.AddBcdByte(destination, source, extend, out carry, out overflow);

            if (memoryMode)
            {
                WriteByte(destinationAddress, result);
            }
            else
            {
                WriteDataRegister(destinationRegister, result, M68kOperandSize.Byte);
            }

            SetBcdFlags(result, carry, overflow);
            AddInstructionCycles(memoryMode ? 18 : 6);
            return true;
        }

        private void SetBcdFlags(byte result, bool carry, bool overflow = false)
        {
            if (result != 0)
            {
                State.SetFlag(M68kCpuState.Zero, false);
            }

            State.SetFlag(M68kCpuState.Negative, (result & 0x80) != 0);
            State.SetFlag(M68kCpuState.Overflow, overflow);
            State.SetFlag(M68kCpuState.Carry, carry);
            State.SetFlag(M68kCpuState.Extend, carry);
        }

        private bool DecodeCmpm(ushort opcode)
        {
            if ((opcode & 0xF138) != 0xB108)
            {
                return false;
            }

            var size = ((opcode >> 6) & 3) switch
            {
                0 => M68kOperandSize.Byte,
                1 => M68kOperandSize.Word,
                2 => M68kOperandSize.Long,
                _ => (M68kOperandSize)0
            };
            if (size == 0)
            {
                return false;
            }

            var destinationRegister = (opcode >> 9) & 7;
            var sourceRegister = opcode & 7;
            var timedLongCompare = size == M68kOperandSize.Long && _m68000BusCycleTiming is not null &&
                !UsesFormatWordExceptionFrames && !_useM68020BriefIndexedAddressing;
            var sourceAddress = State.A[sourceRegister];
            _dataAccessStackedProgramCounter = size != M68kOperandSize.Byte
                ? State.ProgramCounter + 2
                : State.ProgramCounter;
            if (size != M68kOperandSize.Byte && (sourceAddress & 1) != 0)
            {
                SetAddressRegister(sourceRegister, sourceAddress + 2);
                AddInstructionCyclesFromBase(_instructionCycleFloor, 8);
                if (size == M68kOperandSize.Word)
                {
                    _ = ReadWord(sourceAddress);
                }
                else
                {
                    _ = ReadLong(sourceAddress);
                }
            }

            var source = size switch
            {
                M68kOperandSize.Byte => ReadByte(sourceAddress),
                M68kOperandSize.Word => ReadWord(sourceAddress),
                _ when timedLongCompare => ReadLongWithIplSampleBetweenWords(sourceAddress, immediateIpl: true),
                _ => ReadLong(sourceAddress)
            };
            SetAddressRegister(sourceRegister, sourceAddress + AddressIncrement(sourceRegister, size));

            var destinationAddress = State.A[destinationRegister];
            if (size != M68kOperandSize.Byte && (destinationAddress & 1) != 0)
            {
                AddInstructionCyclesFromBase(_instructionCycleFloor, size == M68kOperandSize.Long ? 16 : 12);
            }

            var destination = size switch
            {
                M68kOperandSize.Byte => ReadByte(destinationAddress),
                M68kOperandSize.Word => ReadWord(destinationAddress),
                _ when timedLongCompare => ((uint)ReadWord(destinationAddress) << 16) | ReadWord(destinationAddress + 2),
                _ => ReadLong(destinationAddress)
            };
            SetAddressRegister(destinationRegister, destinationAddress + AddressIncrement(destinationRegister, size));

            _ = Subtract(destination, source, size, setExtend: false, storeResult: false);
            AddInstructionCycles(size == M68kOperandSize.Long ? 20 : 12);
            if (timedLongCompare)
            {
                CommitRequiredSequentialFinalPrefetch(requireTransferRetirementEdge: true);
            }
            return true;
        }

        private void CompleteMultiply(int sourceEaCycles, ushort source, bool signed)
        {
            int multiplyCycles;
            if (typeof(TBus) == typeof(M68010AddressMaskedBus))
            {
                multiplyCycles = signed && (source & 0x8000) != 0 ? 42 : 40;
            }
            else
            {
                multiplyCycles = GetMultiplyCoreCycles(source, signed);
            }
            if (_m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames)
            {
                CompleteM68000PrefetchWithInternalTail(
                    sourceEaCycles + multiplyCycles, multiplyCycles - 4, sampleIplBeforeFetch: true);
            }
            else
            {
                AddInternalNoBusInstructionCycles(
                    sourceEaCycles + multiplyCycles, multiplyCycles, M68kInternalNoBusWindowKind.Multiply);
            }
        }

        private void CompleteWordDivide(int sourceEaCycles, uint dividend, ushort divisor, bool signed)
        {
            var internalCycles = GetDivideCoreCycles(dividend, divisor, signed);
            var instructionCycles = sourceEaCycles + internalCycles + 4;
            if (_m68000BusCycleTiming is not { } busTiming || UsesFormatWordExceptionFrames)
            {
                AddInternalNoBusInstructionCycles(
                    instructionCycles, internalCycles + 4, M68kInternalNoBusWindowKind.Divide);
                return;
            }

            // Resolve the divisor read before starting the internal work, so
            // contention on either transfer adds to the instruction duration.
            FlushDeferredCpuTimingBoundary();
            var operandRetirement = Math.Max(_cpuRetireBusCycle, _cpuBusCycle - busTiming.M68000BusCycleStartDelay);
            var divideStart = Math.Max(_instructionCycleStart + sourceEaCycles, operandRetirement);
            var divideEnd = divideStart + internalCycles;
            State.Cycles = divideEnd;

            // A nonnegative dividend and negative divisor poll two clocks
            // earlier unless the divider takes the absolute-overflow path.
            var earlyIplPoll = signed && (int)dividend >= 0 && (short)divisor < 0 &&
                (dividend >> 16) < (uint)-(int)(short)divisor;
            _instructionInterruptSample = new M68000InterruptSample(divideEnd - (earlyIplPoll ? 2 : 0));
            RegisterDeferredInterruptSamples();
            AddInstructionCycles(instructionCycles);
            CommitRequiredSequentialFinalPrefetch(requireTransferRetirementEdge: true);
        }

        private void CompleteM68000PrefetchWithInternalTail(
            int cycles, int internalCycles, bool sampleIplBeforeFetch = false)
        {
            AddInstructionCycles(cycles);
            if (!_useM68020BriefIndexedAddressing && _m68000BusCycleTiming is not null)
            {
                // Preserve internal execution after a contended final refill.
                CommitRequiredSequentialFinalPrefetch(sampleIplBeforeFetch: sampleIplBeforeFetch);
                AddInstructionCyclesFromBase(_cpuRetireBusCycle, internalCycles);
            }
        }

        private bool DecodeExchange(ushort opcode)
        {
            var left = (opcode >> 9) & 7;
            var right = opcode & 7;
            if ((opcode & 0xF1F8) == 0xC140)
            {
                (State.D[left], State.D[right]) = (State.D[right], State.D[left]);
                CompleteM68000PrefetchWithInternalTail(6, 2, sampleIplBeforeFetch: true);
                return true;
            }

            if ((opcode & 0xF1F8) == 0xC148)
            {
                var value = State.A[left];
                SetAddressRegister(left, State.A[right]);
                SetAddressRegister(right, value);
                CompleteM68000PrefetchWithInternalTail(6, 2, sampleIplBeforeFetch: true);
                return true;
            }

            if ((opcode & 0xF1F8) == 0xC188)
            {
                var value = State.D[left];
                State.D[left] = State.A[right];
                SetAddressRegister(right, value);
                CompleteM68000PrefetchWithInternalTail(6, 2, sampleIplBeforeFetch: true);
                return true;
            }

            return false;
        }

        private uint ReadLongExtendSource(uint address)
        {
            try
            {
                return ReadLong(address);
            }
            catch (M68040MmuFaultException ex) when (State.M68060StackModeEnabled)
            {
                ex.MarkReadOnlyOperand();
                throw;
            }
        }

        private void DecodeAddSubX(bool add, int opmode, int mode, int destinationRegister, int sourceRegister)
        {
            var size = opmode switch
            {
                4 => M68kOperandSize.Byte,
                5 => M68kOperandSize.Word,
                _ => M68kOperandSize.Long
            };
            uint source;
            uint destination;
            uint destinationAddress = 0;
            var longExtendBusTiming = mode != 0 && size == M68kOperandSize.Long &&
                !UsesFormatWordExceptionFrames && !_useM68020BriefIndexedAddressing ? _m68000BusCycleTiming : null;
            if (mode == 0)
            {
                source = State.D[sourceRegister];
                destination = State.D[destinationRegister];
            }
            else
            {
                var increment = AddressIncrement(sourceRegister, size);
                _dataAccessStackedProgramCounter = State.ProgramCounter + 2;
                _dataReadFaultAccessKind = M68kBusAccessKind.CpuDataRead;
                var sourceAddress = State.A[sourceRegister] - increment;
                if (size != M68kOperandSize.Long)
                {
                    SetAddressRegister(sourceRegister, sourceAddress);
                }

                AddInstructionCyclesFromBase(_instructionCycleFloor, 10);
                if (longExtendBusTiming is { } busTiming)
                {
                    AdvanceM68000InternalCyclesAfterBusTransfer(busTiming, 2);
                }

                source = size switch
                {
                    M68kOperandSize.Byte => ReadByte(sourceAddress),
                    M68kOperandSize.Word => ReadWord(sourceAddress),
                    _ when _useM68020BriefIndexedAddressing => ReadLongExtendSource(sourceAddress),
                    _ => ReadLongDescending(sourceAddress)
                };
                if (size == M68kOperandSize.Long)
                {
                    SetAddressRegister(sourceRegister, sourceAddress);
                }

                AddInstructionCyclesFromBase(_instructionCycleFloor, size == M68kOperandSize.Long ? 8 : 4);
                destinationAddress = State.A[destinationRegister] - AddressIncrement(destinationRegister, size);
                if (size != M68kOperandSize.Long)
                {
                    SetAddressRegister(destinationRegister, destinationAddress);
                }

                destination = size switch
                {
                    M68kOperandSize.Byte => ReadByte(destinationAddress),
                    M68kOperandSize.Word => ReadWord(destinationAddress),
                    _ when _useM68020BriefIndexedAddressing => ReadLong(destinationAddress),
                    _ => ReadLongDescending(destinationAddress, sampleIplBetweenWords: longExtendBusTiming is not null)
                };
                if (size == M68kOperandSize.Long)
                {
                    SetAddressRegister(destinationRegister, destinationAddress);
                }
            }

            var result = add
                ? AddWithExtend(destination, source, size)
                : SubtractWithExtend(destination, source, size);
            if (mode == 0)
            {
                WriteDataRegister(destinationRegister, result, size);
            }
            else if (size == M68kOperandSize.Byte)
            {
                WriteByte(destinationAddress, (byte)result);
            }
            else if (size == M68kOperandSize.Word)
            {
                WriteWord(destinationAddress, (ushort)result);
            }
            else if (_useM68020BriefIndexedAddressing)
            {
                WriteLong(destinationAddress, result);
            }
            else if (longExtendBusTiming is not null)
            {
                WriteWord(destinationAddress + 2, (ushort)result);
                PrefetchFallthroughBeforeMemoryWriteback();
                WriteWord(destinationAddress, (ushort)(result >> 16));
            }
            else
            {
                WriteLongDescending(destinationAddress, result);
            }

            AddInstructionCycles(mode == 0
                ? size == M68kOperandSize.Long ? 8 : 4
                : size == M68kOperandSize.Long ? 30 : 18);
        }

        private bool DecodeShiftRotate(ushort opcode)
        {
            if ((opcode & 0xF000) != 0xE000)
            {
                return false;
            }

            if ((opcode & 0x00C0) == 0x00C0)
            {
                if ((opcode & 0x0800) != 0)
                {
                    RaiseException(4, State.LastInstructionProgramCounter, 34);
                    return true;
                }

                var memoryMode = (opcode >> 3) & 7;
                var memoryReg = opcode & 7;
                if (!IsMemoryAlterableEffectiveAddress(memoryMode, memoryReg))
                {
                    RaiseException(4, State.LastInstructionProgramCounter, 34);
                    return true;
                }

                var ea = ResolveEa(
                    memoryMode,
                    memoryReg,
                    M68kOperandSize.Word,
                    write: true,
                    completeWordPostIncrementBeforeRead: true);
                AddInstructionCyclesFromBase(_instructionCycleFloor, 4);
                var value = ea.Read() & 0xFFFF;
                var type = (opcode >> 9) & 3;
                var left = (opcode & 0x0100) != 0;
                var result = Shift(value, 1, M68kOperandSize.Word, type, left);
                ea.Write(result);
                AddInstructionCycles(8 + ea.EaCycles);
                return true;
            }

            var reg = opcode & 7;
            var size = ((opcode >> 6) & 3) switch
            {
                0 => M68kOperandSize.Byte,
                1 => M68kOperandSize.Word,
                2 => M68kOperandSize.Long,
                _ => (M68kOperandSize)0
            };
            if (size == 0)
            {
                return false;
            }

            var count = (opcode >> 9) & 7;
            if ((opcode & 0x0020) != 0)
            {
                count = (int)(State.D[count] & 63);
            }
            else if (count == 0)
            {
                count = 8;
            }

            var typeRegister = (opcode >> 3) & 3;
            var leftRegister = (opcode & 0x0100) != 0;
            var valueRegister = State.D[reg] & M68kCpuState.Mask(size);
            var shifted = Shift(valueRegister, count, size, typeRegister, leftRegister);
            WriteDataRegister(reg, shifted, size);
            CompleteRegisterShift(GetRegisterShiftCycles(size, count));
            return true;
        }

        private void WriteMovemOperand(uint address, uint value, M68kOperandSize size, uint calculatedAddress, bool descending)
        {
            try
            {
                if (size == M68kOperandSize.Word) WriteWord(address, (ushort)value);
                else if (descending) WriteLongDescending(address, value);
                else WriteLong(address, value);
            }
            catch (M68040MmuFaultException ex) when (ex.Fault.Write &&
                ex.Fault.AccessKind == M68kBusAccessKind.CpuDataWrite)
            {
                // The 040 fallback shares this decoder. Preserve its existing
                // split-store order and the original operand size/data latched
                // by the logical bus; add only MOVEM's calculated EA for CM.
                throw new M68040MmuFaultException(ex.Fault with { MovemEffectiveAddress = calculatedAddress });
            }
        }

        private void DecodeMovem(ushort opcode)
        {
            var size = (opcode & 0x0040) == 0 ? M68kOperandSize.Word : M68kOperandSize.Long;
            var directionMemoryToRegisters = (opcode & 0x0400) != 0;
            var mode = (opcode >> 3) & 7;
            var reg = opcode & 7;
            if (directionMemoryToRegisters && mode == 3 &&
                _m68000BusCycleTiming is not null && !_useM68020BriefIndexedAddressing)
            {
                // Postincrement loads sample IPL before the mask refill. An
                // interrupt arriving during the loads waits for the successor.
                SampleM68000IplAtCurrentBusPhase(immediate: true);
            }
            var m68000LongPredecrementStore = !directionMemoryToRegisters && mode == 4 &&
                size == M68kOperandSize.Long && _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames;
            var registerMask = m68000LongPredecrementStore
                ? (ushort)FetchImmediateWithoutPrefetchTopUp(M68kOperandSize.Word)
                : FetchWord();

            if (!directionMemoryToRegisters && mode == 4)
            {
                if (m68000LongPredecrementStore)
                {
                    // Consuming the mask fetches the next opcode. IRC is refilled
                    // only after the transfers, even when DMA delays them.
                    PrefetchNextOpcodeBeforeMoveMemoryWriteback();
                }
                var address = State.A[reg];
                var calculatedAddress = address;
                _dataAccessStackedProgramCounter = State.ProgramCounter + 2;
                var predecrementTransferCycles = size == M68kOperandSize.Long ? 8 : 4;
                var predecrementTransferred = 0;
                for (var bit = 0; bit < 16; bit++)
                {
                    if ((registerMask & (1 << bit)) == 0)
                    {
                        continue;
                    }

                    var register = 15 - bit;
                    address -= (uint)size;
                    var value = register < 8 ? State.D[register] : State.A[register - 8];
                    if (_useM68020BriefIndexedAddressing && register == reg + 8)
                        value = unchecked(value - (uint)size);
                    AddInstructionCycles(12 + (predecrementTransferred * predecrementTransferCycles));
                    WriteMovemOperand(address, value, size, calculatedAddress, descending: true);

                    predecrementTransferred++;
                }

                SetAddressRegister(reg, address);
                AddInstructionCycles(8 + CountBits(registerMask) * predecrementTransferCycles);
                if (m68000LongPredecrementStore)
                {
                    CommitRequiredSequentialFinalPrefetch(
                        sampleIplBeforeFetch: true, requireTransferRetirementEdge: true);
                }
                else
                {
                    CommitMovemRetirementPrefetchIfRequestPhaseStarted();
                }
                return;
            }

            if (directionMemoryToRegisters && mode == 6 &&
                _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames)
            {
                // The mask fetch refills the index extension. Its wait
                // states must retire before the two index clocks begin.
                State.Cycles = Math.Max(State.Cycles, _cpuBusReadyCycle);
                AddPendingInternalCycles(2);
            }

            var m68000LongDisplacementStore = !directionMemoryToRegisters &&
                size == M68kOperandSize.Long && mode == 5 && !UsesFormatWordExceptionFrames;
            var m68000LongIndirectStore = !directionMemoryToRegisters && mode == 2 &&
                size == M68kOperandSize.Long && _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames;
            var ea = m68000LongDisplacementStore
                ? ResolveEaWithoutPrefetchTopUp(mode, reg, size, write: true, addressOnly: true)
                : ResolveEa(mode, reg, size, write: !directionMemoryToRegisters, addressOnly: true);
            if (m68000LongDisplacementStore)
            {
                // MOVEM selects the opcode before the stores and refills IRC afterward.
                PrefetchNextOpcodeBeforeMoveMemoryWriteback();
            }
            var current = ea.Address;
            _dataAccessStackedProgramCounter = State.ProgramCounter + 2;
            _dataReadFaultAccessKind = ea.ReadFaultAccessKind;
            var transferCycles = size == M68kOperandSize.Long ? 8 : 4;
            var transferred = 0;
            for (var register = 0; register < 16; register++)
            {
                if ((registerMask & (1 << register)) == 0)
                {
                    continue;
                }

                if (directionMemoryToRegisters)
                {
                    var readFaultBaseCycles = size == M68kOperandSize.Word ? 8 : 4;
                    AddInstructionCycles(readFaultBaseCycles + ea.EaCycles + (transferred * transferCycles));
                    uint value;
                    try
                    {
                        value = size == M68kOperandSize.Word
                            ? M68kCpuState.SignExtend(ReadWord(current), M68kOperandSize.Word)
                            : ReadLong(current);
                    }
                    catch (M68040MmuFaultException ex) when (!ex.Fault.Write &&
                        ex.Fault.AccessKind == M68kBusAccessKind.CpuDataRead)
                    {
                        // The 040 integer fallback shares this decoder. Keep
                        // the original EA even after loading its base/index.
                        throw new M68040MmuFaultException(ex.Fault with { MovemEffectiveAddress = ea.Address });
                    }
                    if (register < 8)
                    {
                        State.D[register] = value;
                    }
                    else
                    {
                        SetAddressRegister(register - 8, value);
                    }
                }
                else
                {
                    var writeFaultBaseCycles = size == M68kOperandSize.Word ? 8 : 4;
                    AddInstructionCycles(writeFaultBaseCycles + ea.EaCycles + (transferred * transferCycles));
                    var value = register < 8 ? State.D[register] : State.A[register - 8];
                    WriteMovemOperand(current, value, size, ea.Address, descending: false);
                }

                current += (uint)size;
                transferred++;
            }

            if (directionMemoryToRegisters && !_useM68020BriefIndexedAddressing)
            {
                // The 68000/68010 read sequence finishes with one ignored word
                // at the next address, even for an empty mask. It is a real
                // data-bus transfer, before postincrement writeback and the
                // final prefetch, not additional internal execution time.
                _ = ReadWord(current);
            }

            if (directionMemoryToRegisters && mode == 3)
            {
                SetAddressRegister(reg, current);
            }

            var baseCycles = directionMemoryToRegisters
                ? (size == M68kOperandSize.Word ? 8 : 4) + ea.EaCycles
                : size == M68kOperandSize.Word ? 4 + ea.EaCycles : ea.EaCycles;
            AddInstructionCycles(baseCycles + CountBits(registerMask) * (size == M68kOperandSize.Long ? 8 : 4));
            if (directionMemoryToRegisters && !_useM68020BriefIndexedAddressing)
            {
                // The final instruction word follows the ignored data read.
                // It is required by MOVEM itself, even when contention has
                // already carried the bus beyond the nominal retire floor.
                var readyCycle = TopUpPrefetchOne(
                    out _,
                    M68kInstructionFetchPublicationPhase.Required,
                    long.MinValue,
                    CaptureInstructionFetchPublicationContext(),
                    commitPendingSuccessor: true);
                _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, readyCycle);
                _skipRetirePrefetchTopUp = true;
            }
            else if (m68000LongDisplacementStore || m68000LongIndirectStore)
            {
                // The indirect store also requires its final IRC refill after
                // the transfers. A waited write cannot defer it into the next
                // instruction, where a cold queue would fetch ahead of data.
                CommitRequiredSequentialFinalPrefetch(
                    sampleIplBeforeFetch: true, requireTransferRetirementEdge: true);
            }
        }

        private EaOperand ResolveEa(
            int mode,
            int reg,
            M68kOperandSize size,
            bool write = false,
            bool addressOnly = false,
            bool completeWordPostIncrementBeforeRead = false,
            int addressErrorStackedProgramCounterOffset = 0)
        {
            switch (mode)
            {
                case 0:
                    return EaOperand.DataRegister(this, reg, size);
                case 1:
                    return EaOperand.AddressRegister(this, reg, size);
                case 2:
                    return EaOperand.Memory(
                        this,
                        State.A[reg],
                        size,
                        GetEaOperandCycles(mode, reg, size),
                        unchecked((uint)(State.ProgramCounter + addressErrorStackedProgramCounterOffset)));
                case 3:
                {
                    var address = State.A[reg];
                    return addressOnly
                        ? EaOperand.Memory(
                            this,
                            address,
                            size,
                            GetEaOperandCycles(mode, reg, size),
                            unchecked((uint)(State.ProgramCounter + addressErrorStackedProgramCounterOffset)))
                        : EaOperand.Memory(
                            this,
                            address,
                            size,
                            GetEaOperandCycles(mode, reg, size),
                            unchecked((uint)(State.ProgramCounter + addressErrorStackedProgramCounterOffset)),
                            reg,
                            AddressIncrement(reg, size),
                            completePostIncrementOnRead: !write,
                            completePostIncrementBeforeRead: completeWordPostIncrementBeforeRead && size == M68kOperandSize.Word);
                }
                case 4:
                {
                    var predecrementAddress = State.A[reg] - AddressIncrement(reg, size);
                    if (!(write && size == M68kOperandSize.Long))
                    {
                        SetAddressRegister(reg, predecrementAddress);
                    }

                    return EaOperand.Memory(
                        this,
                        predecrementAddress,
                        size,
                        GetEaOperandCycles(mode, reg, size),
                        unchecked((uint)(GetPredecrementStackedProgramCounter(size) +
                            (write && size == M68kOperandSize.Long ? 2u : 0u) +
                            addressErrorStackedProgramCounterOffset)),
                        descendingLongWrite: true,
                        delayedPredecrementRegister: write && size == M68kOperandSize.Long ? reg : -1,
                        delayedPredecrementValue: predecrementAddress);
                }
                case 5:
                {
                    var extensionAddress = State.ProgramCounter;
                    var displacement = unchecked((short)FetchWord());
                    return EaOperand.Memory(
                        this,
                        (uint)(State.A[reg] + displacement),
                        size,
                        GetEaOperandCycles(mode, reg, size),
                        unchecked((uint)(extensionAddress +
                            (write && size == M68kOperandSize.Long ? 2u : 0u) +
                            addressErrorStackedProgramCounterOffset)));
                }
                case 6:
                {
                    var extensionAddress = State.ProgramCounter;
                    var extension = FetchWord();
                    return EaOperand.Memory(
                        this,
                        CalculateBriefIndexedAddress(State.A[reg], extension),
                        size,
                        GetEaOperandCycles(mode, reg, size),
                        unchecked((uint)(extensionAddress +
                            (write && size == M68kOperandSize.Long ? 2u : 0u) +
                            addressErrorStackedProgramCounterOffset)));
                }
                case 7:
                    return ResolveMode7(reg, size, write, addressErrorStackedProgramCounterOffset);
                default:
                    throw new InvalidOperationException("Invalid effective address mode.");
            }
        }

        private EaOperand ResolveEaWithoutPrefetchTopUp(
            int mode,
            int reg,
            M68kOperandSize size,
            bool write = false,
            bool addressOnly = false,
            bool completeWordPostIncrementBeforeRead = false,
            int addressErrorStackedProgramCounterOffset = 0)
        {
            var previous = _consumeWithoutPrefetch;
            _consumeWithoutPrefetch = true;
            try
            {
                return ResolveEa(
                    mode,
                    reg,
                    size,
                    write,
                    addressOnly,
                    completeWordPostIncrementBeforeRead,
                    addressErrorStackedProgramCounterOffset);
            }
            finally
            {
                _consumeWithoutPrefetch = previous;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint CalculateBriefIndexedAddress(uint baseAddress, ushort extension)
        {
            // The 040 integer fallback retains its existing brief/68000-cycle
            // policy. Full operands must be resolved before any operand
            // access, never retried through another core after side effects.
            if (_useM68020BriefIndexedAddressing && (extension & 0x100) != 0)
            {
                var bdSize = (extension >> 4) & 3;
                var indirect = extension & 7;
                var indexSuppressed = (extension & 0x40) != 0;
                if (bdSize == 0 || (extension & 8) != 0 || indirect == 4 || (indexSuppressed && indirect >= 5))
                    throw new UnsupportedM68kOpcodeException(State.LastOpcode, State.LastInstructionProgramCounter);
                var index = indexSuppressed ? 0u : M68kIntegerSemantics.CalculateM68020BriefIndexedIndexValue(extension, State.D, State.A);
                var bd = bdSize == 2 ? unchecked((uint)(int)(short)FetchWord()) : bdSize == 3 ? FetchLong() : 0u;
                var odSize = indirect & 3;
                var od = odSize == 2 ? unchecked((uint)(int)(short)FetchWord()) : odSize == 3 ? FetchLong() : 0u;
                var address = unchecked(((extension & 0x80) != 0 ? 0u : baseAddress) + bd);
                if (indirect == 0) return unchecked(address + index);
                var pointer = ReadLong(unchecked(address + (indirect < 4 ? index : 0u)));
                return unchecked(pointer + od + (indirect >= 5 ? index : 0u));
            }
            if (_useM68020BriefIndexedAddressing &&
                (extension & 0x0100) == 0 &&
                M68kIntegerSemantics.TryCalculateM68020BriefIndexedAddress(
                    baseAddress,
                    extension,
                    State.D,
                    State.A,
                    out var scaledAddress))
            {
                return scaledAddress;
            }

            return M68kIntegerSemantics.CalculateM68000BriefIndexedAddress(
                baseAddress,
                extension,
                State.D,
                State.A);
        }

        private uint GetPredecrementStackedProgramCounter(M68kOperandSize size)
            => size == M68kOperandSize.Word ? State.ProgramCounter + 2 : State.ProgramCounter;

        private EaOperand ResolveMode7(
            int reg,
            M68kOperandSize size,
            bool write = false,
            int addressErrorStackedProgramCounterOffset = 0)
        {
            switch (reg)
            {
                case 0:
                {
                    var address = (uint)(short)FetchWord();
                    return EaOperand.Memory(this, address, size, GetEaOperandCycles(7, reg, size), State.ProgramCounter);
                }
                case 1:
                {
                    var extensionAddress = State.ProgramCounter;
                    var address = FetchLong();
                    return EaOperand.Memory(
                        this,
                        address,
                        size,
                        GetEaOperandCycles(7, reg, size),
                        unchecked((uint)(State.ProgramCounter + addressErrorStackedProgramCounterOffset)));
                }
                case 2:
                    return ResolvePcRelative(size);
                case 3:
                    return ResolvePcIndexed(size);
                case 4:
                    return EaOperand.Immediate(this, FetchImmediate(size), size);
                default:
                    return RaiseIllegalInstruction();
            }
        }

        private EaOperand RaiseIllegalInstruction()
        {
            RaiseException(4, State.LastInstructionProgramCounter, 34);
            throw M68kIllegalInstructionException.Instance;
        }

        private EaOperand ResolvePcRelative(M68kOperandSize size)
        {
            var extensionAddress = State.ProgramCounter;
            var displacement = unchecked((short)FetchWord());
            return EaOperand.Memory(
                this,
                (uint)(extensionAddress + displacement),
                size,
                GetEaOperandCycles(7, 2, size),
                extensionAddress,
                readFaultAccessKind: M68kBusAccessKind.CpuInstructionFetch);
        }

        private EaOperand ResolvePcIndexed(M68kOperandSize size)
        {
            var extensionAddress = State.ProgramCounter;
            var extension = FetchWord();
            return EaOperand.Memory(
                this,
                CalculateBriefIndexedAddress(extensionAddress, extension),
                size,
                GetEaOperandCycles(7, 3, size),
                extensionAddress,
                readFaultAccessKind: M68kBusAccessKind.CpuInstructionFetch);
        }

        private uint ReadEaValue(EaOperand operand)
        {
            return operand.Read();
        }

        private void WriteDataRegister(int reg, uint value, M68kOperandSize size)
        {
            var mask = M68kCpuState.Mask(size);
            State.D[reg] = size == M68kOperandSize.Long
                ? value
                : (State.D[reg] & ~mask) | (value & mask);
        }

        private void SetAddressRegister(int reg, uint value)
        {
            if (reg == 7)
            {
                State.SetActiveStackPointer(value);
                return;
            }

            State.A[reg] = value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ExecuteLeaDisplacementToAddress(int sourceRegister, int destinationRegister)
        {
            var displacement = unchecked((short)FetchWord());
            SetAddressRegister(destinationRegister, unchecked((uint)(State.A[sourceRegister] + displacement)));
            AddInstructionCycles(8);
        }

        private uint Add(uint destination, uint source, M68kOperandSize size, bool setExtend)
        {
            var arithmetic = M68kIntegerSemantics.Add(destination, source, size);
            State.SetNegativeZero(arithmetic.Value, size);
            State.SetFlag(M68kCpuState.Overflow, arithmetic.Overflow);
            State.SetFlag(M68kCpuState.Carry, arithmetic.Carry);
            if (setExtend)
            {
                State.SetFlag(M68kCpuState.Extend, arithmetic.Carry);
            }

            return arithmetic.Value;
        }

        private uint AddWithExtend(uint destination, uint source, M68kOperandSize size)
        {
            var extend = State.GetFlag(M68kCpuState.Extend) ? 1u : 0u;
            var arithmetic = M68kIntegerSemantics.Add(destination, source, size, extend);
            if (arithmetic.Value != 0)
            {
                State.SetFlag(M68kCpuState.Zero, false);
            }

            State.SetFlag(M68kCpuState.Negative, (arithmetic.Value & M68kCpuState.SignBit(size)) != 0);
            State.SetFlag(M68kCpuState.Overflow, arithmetic.Overflow);
            State.SetFlag(M68kCpuState.Carry, arithmetic.Carry);
            State.SetFlag(M68kCpuState.Extend, arithmetic.Carry);
            return arithmetic.Value;
        }

        private uint Subtract(uint destination, uint source, M68kOperandSize size, bool setExtend, bool storeResult = true)
        {
            var arithmetic = M68kIntegerSemantics.Subtract(destination, source, size);
            State.SetNegativeZero(arithmetic.Value, size);
            State.SetFlag(M68kCpuState.Overflow, arithmetic.Overflow);
            State.SetFlag(M68kCpuState.Carry, arithmetic.Carry);
            if (setExtend)
            {
                State.SetFlag(M68kCpuState.Extend, arithmetic.Carry);
            }

            _ = storeResult;
            return arithmetic.Value;
        }

        private uint SubtractWithExtend(uint destination, uint source, M68kOperandSize size)
        {
            var extend = State.GetFlag(M68kCpuState.Extend) ? 1u : 0u;
            var arithmetic = M68kIntegerSemantics.Subtract(destination, source, size, extend);
            if (arithmetic.Value != 0)
            {
                State.SetFlag(M68kCpuState.Zero, false);
            }

            State.SetFlag(M68kCpuState.Negative, (arithmetic.Value & M68kCpuState.SignBit(size)) != 0);
            State.SetFlag(M68kCpuState.Overflow, arithmetic.Overflow);
            State.SetFlag(M68kCpuState.Carry, arithmetic.Carry);
            State.SetFlag(M68kCpuState.Extend, arithmetic.Carry);
            return arithmetic.Value;
        }

        private uint Shift(uint value, int count, M68kOperandSize size, int type, bool left)
        {
            var shifted = M68kIntegerSemantics.Shift(value, count, size, type, left, State.GetFlag(M68kCpuState.Extend));
            State.SetNegativeZero(shifted.Value, size);
            State.SetFlag(M68kCpuState.Carry, shifted.Carry);
            if (shifted.ExtendChanged)
            {
                State.SetFlag(M68kCpuState.Extend, shifted.Extend);
            }

            State.SetFlag(M68kCpuState.Overflow, shifted.Overflow);
            return shifted.Value;
        }

        private void SetCcr(ushort value)
        {
            State.StatusRegister = (ushort)((State.StatusRegister & 0xFFE0) | (value & 0x001F));
        }

        private void CompleteMoveToCcr(ushort value, int cycles)
        {
            if (_m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames &&
                ExternalInstructionWordReader is null)
            {
                // The original fetch of the next opcode is discarded. After
                // four internal clocks, the 68000 reads it again and polls IPL
                // before refilling the second word of the queue.
                CommitIssuedPendingPrefetch();
                FlushDeferredCpuTimingBoundary();
                State.Cycles = Math.Max(State.Cycles, _cpuBusReadyCycle);
                AddPendingInternalCycles(4);
                SetCcr(value);
                FlushPrefetch();
                _prefetchAddress = State.ProgramCounter;
                TopUpPrefetchOne();
                CommitRequiredSequentialFinalPrefetch(
                    sampleIplBeforeFetch: true, requireTransferRetirementEdge: true);
            }
            else
            {
                SetCcr(value);
            }

            AddInstructionCycles(cycles);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetLogicFlags(uint value, M68kOperandSize size)
        {
            State.SetSizedLogicFlags(value, size);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CheckCondition(int condition)
            => M68kIntegerSemantics.EvaluateCondition(State.StatusRegister, condition);

        private static M68kOperandSize DecodeImmediateSize(ushort opcode)
        {
            return ((opcode >> 6) & 3) switch
            {
                0 => M68kOperandSize.Byte,
                1 => M68kOperandSize.Word,
                2 => M68kOperandSize.Long,
                _ => (M68kOperandSize)0
            };
        }

        private uint FetchImmediate(
            M68kOperandSize size,
            bool sampleIplBetweenLongWords = false)
        {
            if (size == M68kOperandSize.Byte)
            {
                return (uint)(FetchWord() & 0xFF);
            }

            if (size == M68kOperandSize.Word)
            {
                return FetchWord();
            }

            var high = FetchWord();
            if (sampleIplBetweenLongWords)
            {
                // Long SUBI/ADDI poll the current IPL pins after the first
                // immediate micro-operation refills IRC with the low word.
                SampleM68000IplAtCurrentBusPhase();
            }
            var low = FetchWord();
            return ((uint)high << 16) | low;
        }

        private uint FetchImmediateWithoutPrefetchTopUp(M68kOperandSize size)
        {
            var previous = _consumeWithoutPrefetch;
            _consumeWithoutPrefetch = true;
            try
            {
                return FetchImmediate(size);
            }
            finally
            {
                _consumeWithoutPrefetch = previous;
            }
        }

        private uint FetchLongWithoutPrefetchTopUp()
        {
            var previous = _consumeWithoutPrefetch;
            _consumeWithoutPrefetch = true;
            try
            {
                return FetchLong();
            }
            finally
            {
                _consumeWithoutPrefetch = previous;
            }
        }

        private static int GetImmediateFetchCycles(M68kOperandSize size)
            => size == M68kOperandSize.Long ? 8 : 4;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort FetchOpcodeWord()
        {
            if (ExternalInstructionWordReader is { } reader) return reader();
            var address = State.ProgramCounter;
            if (_prefetchCount == 0 || _prefetchAddress != address)
            {
                FullPrefetch(address);
            }

            return ConsumePrefetchedWord();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected ushort FetchWord()
        {
            if (ExternalInstructionWordReader is { } reader) return reader();
            var address = State.ProgramCounter;
            if (_prefetchCount == 0 || _prefetchAddress != address)
            {
                if (_consumeWithoutPrefetch)
                {
                    FillPrefetchSlot(address);
                }
                else
                {
                    FullPrefetch(address);
                }
            }

            var value = ConsumePrefetchedWord();
            if (!_consumeWithoutPrefetch)
            {
                TopUpPrefetchOne();
            }

            return value;
        }

        private uint FetchLong()
        {
            var high = FetchWord();
            var low = FetchWord();
            return ((uint)high << 16) | low;
        }

        private void FlushPrefetch()
        {
            _prefetchCount = 0;
            _hasPendingPrefetch = false;
            _pendingPrefetchAddress = 0;
            _pendingPrefetchEarliestCycle = 0;
            _pendingPrefetchBlocksInstructionEntry = false;
            _pendingPrefetchAddressPhaseIssued = false;
            _prefetchDeferredCpuBusBatchEligible0 = false;
            _prefetchDeferredCpuBusBatchEligible1 = false;
            _consumeWithoutPrefetch = false;
            _skipRetirePrefetchTopUp = false;
        }

        protected void SetProgramCounterAndFlushPrefetch(uint target)
        {
            CommitIssuedPendingPrefetch();
            State.ProgramCounter = target;
            FlushPrefetch();
        }

        private long BranchTo(uint target, uint stackedProgramCounter, bool sampleIplAfterOpcode = false)
        {
            if ((target & 1) != 0)
            {
                _dataAccessStackedProgramCounter = stackedProgramCounter;
                ThrowOddAddressAccess(
                    target,
                    isWrite: false,
                    M68kBusAccessKind.CpuInstructionFetch,
                    useDataAccessStackedProgramCounter: true);
            }

            SetProgramCounterAndFlushPrefetch(target);
            return FullPrefetch(target, sampleIplAfterOpcode);
        }

        private void BranchToAndPrimeTargetOpcode(uint target, uint stackedProgramCounter)
        {
            if ((target & 1) != 0)
            {
                _dataAccessStackedProgramCounter = stackedProgramCounter;
                ThrowOddAddressAccess(
                    target,
                    isWrite: false,
                    M68kBusAccessKind.CpuInstructionFetch,
                    useDataAccessStackedProgramCounter: true);
            }

            SetProgramCounterAndFlushPrefetch(target);
            _prefetchAddress = target;
            var readyCycle = TopUpPrefetchOne();
            _instructionInterruptSample = new M68000InterruptSample(
                readyCycle, _cpuBusReadyTimingToken);
            RegisterDeferredInterruptSamples();
            _skipRetirePrefetchTopUp = true;
        }

        private void TransitionTakenDbccTarget(uint target, uint stackedProgramCounter)
        {
            ValidateBranchTarget(target, stackedProgramCounter);

            // MC68000 DBcc replaces IR/IRC atomically. The target opcode read is
            // followed by the IPL poll and an irrevocable target-extension
            // read. An accepted interrupt discards the values, but exception
            // entry cannot pass the completion of that second transfer.
            SetProgramCounterAndFlushPrefetch(target);
            _prefetchAddress = target;
            var targetPublicationContext = CaptureInstructionFetchPublicationContext();
            var displacedTarget = target + 4 != stackedProgramCounter;
            var targetOpcodeReadyCycle = TopUpPrefetchOne(
                out _,
                displacedTarget
                    ? M68kInstructionFetchPublicationPhase.CommittedDisplacedDbccTargetHead
                    : M68kInstructionFetchPublicationPhase.Required,
                long.MinValue,
                targetPublicationContext);
            _instructionInterruptSample = new M68000InterruptSample(
                targetOpcodeReadyCycle, _cpuBusReadyTimingToken);
            RegisterDeferredInterruptSamples();
            var targetExtensionReadyCycle = TopUpPrefetchOne(
                out _,
				displacedTarget
					? M68kInstructionFetchPublicationPhase.CommittedDisplacedDbccTargetTail
					: M68kInstructionFetchPublicationPhase.CommittedBranchTargetTail,
                long.MinValue,
                targetPublicationContext with
                {
                    PredecessorToken = _prefetchTimingToken0,
                    RequiresIrcGap = _prefetchTimingToken0 != 0
                });

            // The generated CE000 microsequence does not finish until this
            // transfer does. Its frozen completion therefore constrains both
            // normal retirement and exception entry. No separate duration is
            // derived from the incoming queue: any incoming wait was already
            // paid when the displacement word was consumed.
            _cpuRetireBusCycle = Math.Max(
                _cpuRetireBusCycle,
                targetExtensionReadyCycle);
            // IPL is sampled after the target opcode read. An interrupt must
            // retain the committed extension's completion, but DBcc has no
            // further tail after that read. Exception entry supplies its own
            // six internal setup cycles; charging them here would repeat them.
            _exceptionEntryNotBeforeCycle = Math.Max(
                _exceptionEntryNotBeforeCycle,
                targetExtensionReadyCycle);
            _skipRetirePrefetchTopUp = true;
        }

        private void RefillReturnTarget(uint target, uint stackedProgramCounter)
        {
            ValidateBranchTarget(target, stackedProgramCounter);

            // Return instructions poll IPL after fetching the target opcode.
            // The second fetch completes before retirement and exception entry.
            SetProgramCounterAndFlushPrefetch(target);
            _prefetchAddress = target;
            var targetPublicationContext = CaptureInstructionFetchPublicationContext();
            var targetOpcodeReadyCycle = TopUpPrefetchOne(
                out _,
                M68kInstructionFetchPublicationPhase.Required,
                long.MinValue,
                targetPublicationContext);
            _instructionInterruptSample = new M68000InterruptSample(
                targetOpcodeReadyCycle, _cpuBusReadyTimingToken);
            RegisterDeferredInterruptSamples();
            var targetExtensionReadyCycle = TopUpPrefetchOne(
                out _,
                M68kInstructionFetchPublicationPhase.Required,
                long.MinValue,
                targetPublicationContext with
                {
                    PredecessorToken = _prefetchTimingToken0,
                    RequiresIrcGap = _prefetchTimingToken0 != 0
                });
            _cpuRetireBusCycle = Math.Max(
                _cpuRetireBusCycle,
                targetExtensionReadyCycle);
            _exceptionEntryNotBeforeCycle = Math.Max(
                _exceptionEntryNotBeforeCycle,
                targetExtensionReadyCycle);
            _skipRetirePrefetchTopUp = true;
        }

		private void BranchToAndRefillTarget(
			uint target,
			uint stackedProgramCounter,
			bool interruptibleTargetFetch,
			M68kBranchInterruptTransitionKind branchTransitionKind =
				M68kBranchInterruptTransitionKind.Conditional)
		{
			ValidateBranchTarget(target, stackedProgramCounter);
            SetProgramCounterAndFlushPrefetch(target);
            _prefetchAddress = target;
            var targetPublicationContext = CaptureInstructionFetchPublicationContext() with
            {
                PendingInternalCycles = _pendingInternalCycles,
                BranchTransitionKind = branchTransitionKind
            };
            var targetOpcodeReadyCycle = TopUpPrefetchOne(
                out _,
                interruptibleTargetFetch
                    ? M68kInstructionFetchPublicationPhase.InterruptibleBranchTarget
                    : M68kInstructionFetchPublicationPhase.Required,
                long.MinValue,
                targetPublicationContext);
            _instructionInterruptSample = new M68000InterruptSample(
                targetOpcodeReadyCycle, _cpuBusReadyTimingToken);
            RegisterDeferredInterruptSamples();
			var targetExtensionReadyCycle = TopUpPrefetchOne(
				out _,
				interruptibleTargetFetch
					? M68kInstructionFetchPublicationPhase.CancellableSuccessor
					: M68kInstructionFetchPublicationPhase.Required,
                long.MinValue,
                targetPublicationContext with
                {
                    PredecessorToken = _prefetchTimingToken0,
                    RequiresIrcGap = _prefetchTimingToken0 != 0
                });
            _cpuRetireBusCycle = Math.Max(
                _cpuRetireBusCycle,
                targetExtensionReadyCycle);
            _exceptionEntryNotBeforeCycle = Math.Max(
                _exceptionEntryNotBeforeCycle,
                targetExtensionReadyCycle);
			_skipRetirePrefetchTopUp = true;
		}

        private void CompleteTrueDbccFallthrough()
        {
            AddInstructionCycles(12);
            if (!UsesFormatWordExceptionFrames && _m68000BusCycleTiming is not null)
            {
                // DBcc polls IPL between its two fall-through fetches. A
                // waited first fetch must not defer the second to its successor.
                CommitRequiredSequentialFinalPrefetch(
                    sampleIplBeforeFetch: true,
                    requireTransferRetirementEdge: true);
            }
        }

		private void CompleteExpiredDbccRefill(uint abandonedTarget, uint stackedProgramCounter)
        {
            ValidateBranchTarget(abandonedTarget, stackedProgramCounter);
            _ = ReadPrefetchWord(abandonedTarget, out _, out _);
            var readyCycle = FullPrefetch(State.ProgramCounter);
            _instructionInterruptSample = new M68000InterruptSample(
                readyCycle, _cpuBusReadyTimingToken);
            RegisterDeferredInterruptSamples();

            // The expired CE000 DBcc path has already selected the fallthrough
            // opcode when it polls IPL, but its final fallthrough extension read
            // is still an explicit, committed micro-operation. Neither normal
            // retirement nor exception entry may pass that frozen completion.
            _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, readyCycle);
            _exceptionEntryNotBeforeCycle = Math.Max(
                _exceptionEntryNotBeforeCycle,
                readyCycle);
            _nextInstructionFollowsExpiredDbcc = true;
            _skipRetirePrefetchTopUp = true;
        }

        private void ValidateBranchTarget(uint target, uint stackedProgramCounter)
        {
            if ((target & 1) == 0)
            {
                return;
            }

            _dataAccessStackedProgramCounter = stackedProgramCounter;
            ThrowOddAddressAccess(
                target,
                isWrite: false,
                M68kBusAccessKind.CpuInstructionFetch,
                useDataAccessStackedProgramCounter: true);
        }

        private void JumpToSubroutine(
            uint target, uint stackedProgramCounter, bool prefetchBeforeStackWrite, int internalCycles = 0)
        {
            if ((target & 1) != 0)
            {
                _dataAccessStackedProgramCounter = stackedProgramCounter;
                ThrowOddAddressAccess(
                    target,
                    isWrite: false,
                    M68kBusAccessKind.CpuInstructionFetch,
                    useDataAccessStackedProgramCounter: true);
            }

            if (prefetchBeforeStackWrite && !UsesFormatWordExceptionFrames &&
                !_useM68020BriefIndexedAddressing)
            {
                // Fetch the first target word before pushing the return address,
                // then fetch the second target word.
                SampleM68000IplAtCurrentBusPhase();
                if (internalCycles > 0)
                {
                    if (_m68000BusCycleTiming is { } busTiming)
                        AdvanceM68000InternalCyclesAfterBusTransfer(busTiming, internalCycles);
                    else
                        AddPendingInternalCycles(internalCycles);
                }
                SetProgramCounterAndFlushPrefetch(target);
                _prefetchAddress = target;
                TopUpPrefetchOne();
                PushBranchReturnAddress(stackedProgramCounter);
                _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, TopUpPrefetchOne());
                _skipRetirePrefetchTopUp = true;
                return;
            }

            if (prefetchBeforeStackWrite)
            {
                TopUpPrefetchOne();
            }

            if (_useM68020BriefIndexedAddressing && _bus is M68040LogicalBus { IsM68040: true })
            {
                State.SetActiveStackPointer(State.A[7] - 4);
                try
                {
                    WriteLong(State.A[7], State.ProgramCounter);
                }
                catch (M68040MmuFaultException ex)
                {
                    ex.TryCompleteStackWrite(State, target, changesFlow: true);
                    throw;
                }
            }
            else
                PushSubroutineReturnAddress(State.ProgramCounter);
            SetProgramCounterAndFlushPrefetch(target);
            _prefetchAddress = target;
            TopUpPrefetchOne();
            _skipRetirePrefetchTopUp = true;
        }

        private void PushSubroutineReturnAddress(uint value)
        {
            State.SetActiveStackPointer(State.A[7] - 4);
            WriteLongDescending(State.A[7], value);
        }

        private void PushBranchReturnAddress(uint value)
        {
            if (_useM68020BriefIndexedAddressing)
            {
                PushSubroutineReturnAddress(value);
                return;
            }

            PushLongHighWordFirst(value);
        }

        private void ResetPrefetchPipeline()
        {
            FlushPrefetch();
            _cpuBusCycle = State.Cycles;
            _cpuBusReadyCycle = State.Cycles;
            _cpuRetireBusCycle = State.Cycles;
            _exceptionEntryNotBeforeCycle = 0;
            _nextInstructionFollowsExpiredDbcc = false;
            _interruptEntryBranchTailAdjustmentCycles = 0;
            _pendingInternalCycles = 0;
        }

        private void UsePrefetchedInstructionWordForAddressErrorFrame()
        {
            if (_prefetchCount > 0)
            {
                _addressErrorInstructionWord = _prefetchWord0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort ConsumePrefetchedWord()
        {
            if (_prefetchCount == 0)
            {
                FillPrefetchSlot(State.ProgramCounter);
            }

            var value = _prefetchWord0;
            var completedCycle = _prefetchCompletedCycle0;
            if (_prefetchTimingToken0 >= _instructionDeferredCpuTimingDependencyToken)
            {
                _instructionDeferredCpuTimingDependencyToken = _prefetchTimingToken0;
                _instructionDeferredCpuTimingDependencyVirtualReadyCycle = completedCycle;
            }
            var address = _prefetchAddress;
            State.ProgramCounter = unchecked(address + 2);
            if (_pendingInternalCycles != 0)
            {
                State.Cycles += _pendingInternalCycles;
                _pendingInternalCycles = 0;
            }

            if (State.Cycles < completedCycle)
            {
                State.Cycles = completedCycle;
            }

            if (_cpuRetireBusCycle < completedCycle)
            {
                _cpuRetireBusCycle = completedCycle;
            }

            if (_prefetchCount > 1)
            {
                _prefetchAddress = unchecked(address + 2);
                _prefetchWord0 = _prefetchWord1;
                _prefetchCompletedCycle0 = _prefetchCompletedCycle1;
                _prefetchTimingToken0 = _prefetchTimingToken1;
                _prefetchDeferredCpuBusBatchEligible0 = _prefetchDeferredCpuBusBatchEligible1;
                _prefetchCount = 1;
            }
            else
            {
                _prefetchAddress = unchecked(address + 2);
                _prefetchCount = 0;
                _prefetchDeferredCpuBusBatchEligible0 = false;
                _prefetchTimingToken0 = 0;
            }

            _prefetchDeferredCpuBusBatchEligible1 = false;
            _prefetchTimingToken1 = 0;
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort ConsumeSequentialPlannedOpcodeWord()
        {
            System.Diagnostics.Debug.Assert(_prefetchCount == 2);
            System.Diagnostics.Debug.Assert(_prefetchAddress == State.ProgramCounter);

            var value = _prefetchWord0;
            var completedCycle = _prefetchCompletedCycle0;
            if (_prefetchTimingToken0 >= _instructionDeferredCpuTimingDependencyToken)
            {
                _instructionDeferredCpuTimingDependencyToken = _prefetchTimingToken0;
                _instructionDeferredCpuTimingDependencyVirtualReadyCycle = completedCycle;
            }
            var address = _prefetchAddress;
            State.ProgramCounter = unchecked(address + 2);
            if (_pendingInternalCycles != 0)
            {
                State.Cycles += _pendingInternalCycles;
                _pendingInternalCycles = 0;
            }

            if (State.Cycles < completedCycle)
            {
                State.Cycles = completedCycle;
            }

            if (_cpuRetireBusCycle < completedCycle)
            {
                _cpuRetireBusCycle = completedCycle;
            }

            _prefetchAddress = unchecked(address + 2);
            _prefetchWord0 = _prefetchWord1;
            _prefetchCompletedCycle0 = _prefetchCompletedCycle1;
            _prefetchTimingToken0 = _prefetchTimingToken1;
            _prefetchDeferredCpuBusBatchEligible0 = _prefetchDeferredCpuBusBatchEligible1;
            _prefetchDeferredCpuBusBatchEligible1 = false;
            _prefetchTimingToken1 = 0;
            _prefetchCount = 1;
            return value;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private long FullPrefetch(uint address, bool sampleIplAfterOpcode = false)
        {
            if (_hasPendingPrefetch &&
                _pendingPrefetchAddressPhaseIssued &&
                _pendingPrefetchAddress != address)
            {
                CommitIssuedPendingPrefetch();
            }

            var publicationContext = _hasPendingPrefetch &&
                _pendingPrefetchAddress == address
                    ? _pendingPrefetchPublicationContext
                    : CaptureInstructionFetchPublicationContext();
            if (_hasPendingPrefetch && _pendingPrefetchAddress != address)
            {
                _hasPendingPrefetch = false;
                _pendingPrefetchAddress = 0;
                _pendingPrefetchEarliestCycle = 0;
                _pendingPrefetchBlocksInstructionEntry = false;
                _pendingPrefetchAddressPhaseIssued = false;
            }

            _prefetchAddress = address;
            _prefetchCount = 0;
            _prefetchDeferredCpuBusBatchEligible0 = false;
            _prefetchDeferredCpuBusBatchEligible1 = false;
            TopUpPrefetchOne();
            if (sampleIplAfterOpcode)
                SampleM68000IplAtQueuedOpcode();
            return TopUpPrefetchOne(
                out _,
                M68kInstructionFetchPublicationPhase.Required,
                long.MinValue,
                publicationContext with
                {
                    PredecessorToken = _prefetchTimingToken0,
                    RequiresIrcGap = _prefetchTimingToken0 != 0
                });
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long TopUpPrefetchOne()
            => TopUpPrefetchOne(out _);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private long TopUpPrefetchOne(out long requestedCycle)
            => TopUpPrefetchOne(
                out requestedCycle,
                M68kInstructionFetchPublicationPhase.Required,
                long.MinValue,
                CaptureInstructionFetchPublicationContext());

        // Intentionally keep the context by value. A .NET 10 readonly-reference
        // experiment enlarged this hot path and regressed the direct-bus ROM
        // smoke workload; suppressing unobservable capture is the measured win.
        private long TopUpPrefetchOne(
            out long requestedCycle,
            M68kInstructionFetchPublicationPhase publicationPhase,
            long retirementFloor,
            M68kInstructionFetchPublicationContext publicationContext,
            bool commitPendingSuccessor = false,
            bool addressPhaseAlreadyIssued = false,
            long issuedAddressPhaseEarliestCycle = 0)
        {
            if (ExternalInstructionWordReader is not null)
            {
                requestedCycle = State.Cycles;
                return State.Cycles;
            }
            if (_prefetchCount >= 2)
            {
                requestedCycle = _prefetchCompletedCycle1;
                return _prefetchCompletedCycle1;
            }

            var slot = _prefetchCount;
            var address = unchecked(_prefetchAddress + (uint)(slot * 2));
            if (_hasPendingPrefetch)
            {
                System.Diagnostics.Debug.Assert(_pendingPrefetchAddress == address);
                _cpuBusCycle = Math.Max(_cpuBusCycle, _pendingPrefetchEarliestCycle);
                addressPhaseAlreadyIssued |=
                    _pendingPrefetchAddressPhaseIssued;
                if (_pendingPrefetchAddressPhaseIssued)
                {
                    issuedAddressPhaseEarliestCycle = Math.Max(
                        issuedAddressPhaseEarliestCycle,
                        _pendingPrefetchEarliestCycle);
                }
                // An explicit MOVE or admitted retirement fetch can require a
                // successor previously left cancellable. Commit only
                // its ownership: the original phase floor and context still
                // describe the same request, not a newly issued fetch.
                publicationPhase = commitPendingSuccessor &&
                    _pendingPrefetchPublicationPhase ==
                        M68kInstructionFetchPublicationPhase.CancellableSuccessor
                            ? publicationPhase
                            : _pendingPrefetchPublicationPhase;
                retirementFloor = _pendingPrefetchRetirementFloor;
                publicationContext = _pendingPrefetchPublicationContext;
                _hasPendingPrefetch = false;
                _pendingPrefetchAddress = 0;
                _pendingPrefetchEarliestCycle = 0;
                _pendingPrefetchPublicationPhase = M68kInstructionFetchPublicationPhase.Required;
                _pendingPrefetchRetirementFloor = long.MinValue;
                _pendingPrefetchPublicationContext = default;
                _pendingPrefetchVirtualRequestedCycle = 0;
                _pendingPrefetchBlocksInstructionEntry = false;
                _pendingPrefetchAddressPhaseIssued = false;
            }

            var value = ReadPrefetchWord(
                address,
                out var completedCycle,
                out var deferredEligible,
                out requestedCycle,
                publicationPhase,
                retirementFloor,
                in publicationContext,
                addressPhaseAlreadyIssued,
                issuedAddressPhaseEarliestCycle);
            var timingToken = _deferredCpuInstructionTiming?
                .CaptureDeferredCpuInstructionFetchTimingToken() ?? 0;
            if (slot == 0)
            {
                _prefetchWord0 = value;
                _prefetchCompletedCycle0 = completedCycle;
                _prefetchTimingToken0 = timingToken;
                _prefetchDeferredCpuBusBatchEligible0 = deferredEligible;
            }
            else
            {
                _prefetchWord1 = value;
                _prefetchCompletedCycle1 = completedCycle;
                _prefetchTimingToken1 = timingToken;
                _prefetchDeferredCpuBusBatchEligible1 = deferredEligible;
            }

            _prefetchCount = slot + 1;
            return completedCycle;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private M68kInstructionFetchPublicationContext CaptureInstructionFetchPublicationContext()
        {
            // A plain IM68kBus never receives publication metadata. Avoid
            // constructing the large snapshot on every prefetch for simple
            // consumers such as the independent Lightweight engine.
            if (_instructionFetchWindowBus == null)
            {
                return default;
            }

            return new(
                _instructionFetchPublicationGroup,
                _instructionEntryBusCycle,
                _instructionEntryPrefetchCount,
                _instructionEntryReadyCycle0,
                _instructionEntryReadyCycle1,
                _instructionEntryTimingToken0,
                _instructionEntryTimingToken1,
                _instructionCycleStart,
                CapturedDuringDeferredBatch: _deferredCpuBusBatchExecutionActive,
                StatusRegister: State.StatusRegister,
                IplPipelineState: _iplPipelineState,
                LastInterruptSampleCycle: _lastInterruptSampleCycle);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TopUpPrefetchAtRetirement()
        {
            if (ExternalInstructionWordReader is not null) return;
            if ((State.ProgramCounter & 1) != 0)
            {
                return;
            }

            if (_prefetchCount == 0)
            {
                _prefetchAddress = State.ProgramCounter;
            }

            if (_prefetchAddress != State.ProgramCounter)
            {
                return;
            }

            // An empty entry queue is refilled as two distinct micro-operations:
            // select the next opcode and poll IPL, then commit IRC.  Keep the
            // second transfer in the physical retirement tail without letting
            // its later completion replace the opcode's interrupt sample.
            var sampleAfterFirstRefill =
                _prefetchCount == 0 &&
                _instructionInterruptSampleCycle == long.MinValue;

            // Deferred entry now follows the scalar queue shape. Preserve the
            // captured bus phase even when the opcode required an empty-queue
            // refill; the instruction start is not that transfer boundary.
            var retirementPublicationContext = CaptureInstructionFetchPublicationContext();
            while (_prefetchCount < 2)
            {
				var busCycleStartDelay =
					_m68000BusCycleTiming?.M68000BusCycleStartDelay ?? 0;
				var earliestCycle = _hasPendingPrefetch
					? Math.Max(_pendingPrefetchEarliestCycle, _cpuBusCycle)
					: Math.Max(
						State.Cycles + busCycleStartDelay,
						_cpuBusCycle);
				// A pending transfer remains cancellable until its address phase is
				// explicitly recorded as issued. A bus cursor describes eligibility;
				// subtracting the start delay from it does not prove that microcode
				// started the request. An issued phase, however, remains committed even
				// when contention moves completion past the retirement boundary.
				if (!_pendingPrefetchAddressPhaseIssued &&
					earliestCycle + 2 > _instructionCycleFloor)
                {
                    if (!_hasPendingPrefetch)
                    {
                        _hasPendingPrefetch = true;
                        _pendingPrefetchAddress = unchecked(_prefetchAddress + (uint)(_prefetchCount * 2));
                        _pendingPrefetchEarliestCycle = earliestCycle;
                        _pendingPrefetchPublicationPhase =
                            M68kInstructionFetchPublicationPhase.CancellableSuccessor;
                        _pendingPrefetchRetirementFloor = _instructionCycleFloor;
                        _pendingPrefetchPublicationContext =
                            retirementPublicationContext;
                        _pendingPrefetchVirtualRequestedCycle = earliestCycle;
                        _pendingPrefetchBlocksInstructionEntry = false;
                        _pendingPrefetchAddressPhaseIssued = false;
                    }
                    return;
                }

                var readyCycle = TopUpPrefetchOne(
                    out _,
                    M68kInstructionFetchPublicationPhase.RetirementQueue,
                    _instructionCycleFloor,
                    retirementPublicationContext,
                    commitPendingSuccessor: true);
                // Once the retirement fetch has entered the physical bus it is
                // no longer speculative. A wait state may move its completion
                // beyond the nominal instruction floor, and the successor's
                // microcode must not overlap that frozen tail. CE000 performs
                // the final fall-through fetch before dispatching the next
                // instruction (notably CMP; Bcc at a refresh boundary).
                _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, readyCycle);
                if (sampleAfterFirstRefill && _prefetchCount == 1)
                {
                    _instructionInterruptSample = new M68000InterruptSample(
                        readyCycle,
                        _prefetchTimingToken0);
                    RegisterDeferredInterruptSamples();
                    sampleAfterFirstRefill = false;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CommitMovemRetirementPrefetchIfRequestPhaseStarted()
        {
            if (_m68000BusCycleTiming == null ||
                _prefetchCount >= 2 ||
                _prefetchAddress != State.ProgramCounter)
            {
                return;
            }

            var earliestCycle = _hasPendingPrefetch
                ? Math.Max(_pendingPrefetchEarliestCycle, _cpuBusCycle)
                : Math.Max(
                    State.Cycles + _m68000BusCycleTiming.M68000BusCycleStartDelay,
                    _cpuBusCycle);
            var physicalRequestCycle = earliestCycle -
                (_deferredCpuInstructionTiming?.HasPhysicalCpuBusCursor != false
                    ? _m68000BusCycleTiming.M68000BusCycleStartDelay
                    : 0);
            if (physicalRequestCycle >= _instructionCycleFloor ||
                earliestCycle + 2 <= _instructionCycleFloor)
            {
                return;
            }

            var readyCycle = TopUpPrefetchOne(
                out _,
                M68kInstructionFetchPublicationPhase.RetirementQueue,
                _instructionCycleFloor,
                CaptureInstructionFetchPublicationContext());
            _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, readyCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AppendSequentialPlannedPrefetchWord()
        {
            System.Diagnostics.Debug.Assert(_prefetchCount == 1);
            System.Diagnostics.Debug.Assert(_prefetchAddress == State.ProgramCounter);
            TopUpPrefetchAtRetirement();
        }


        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool PrepareM68000ShortSourceEaCalculation(int mode, int register, M68kOperandSize size)
        {
            if (size == M68kOperandSize.Long || _m68000BusCycleTiming is null ||
                UsesFormatWordExceptionFrames || _useM68020BriefIndexedAddressing ||
                !(mode is 4 or 6 || (mode == 7 && register == 3)))
            {
                return false;
            }

            // The address calculation precedes the indexed refill or predecrement read.
            AddPendingInternalCycles(2);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool PrepareM68000LongMemoryOperand(int mode, int register, M68kOperandSize size)
        {
            if (size != M68kOperandSize.Long || mode < 2 || (mode == 7 && register >= 4) ||
                _m68000BusCycleTiming is not { } busTiming ||
                UsesFormatWordExceptionFrames || _useM68020BriefIndexedAddressing)
            {
                return false;
            }

            if (mode is 4 or 6 || (mode == 7 && register == 3))
            {
                // Predecrement and brief indexed forms spend two clocks before
                // their first transfer, including the indexed extension refill.
                AdvanceM68000InternalCyclesAfterBusTransfer(busTiming, 2);
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PrefetchFallthroughBeforeMemoryWriteback()
        {
            if ((State.ProgramCounter & 1) != 0)
            {
                return;
            }

            if (_prefetchCount == 0)
            {
                _prefetchAddress = State.ProgramCounter;
            }

            if (_prefetchAddress == State.ProgramCounter)
            {
                TopUpPrefetchOne();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PrefetchNextOpcodeBeforeMoveMemoryWriteback(bool sampleIplBeforeWrite = false)
        {
            if ((State.ProgramCounter & 1) != 0)
            {
                return;
            }

            // A 68000 MOVE with a destination extension commits the
            // next opcode before memory writeback, but not the word after it.
            // This order is independent of which instruction filled IR/IRC;
            // a preceding expired DBcc does not move the write ahead of it.
            // Long immediate sources can already leave that opcode queued.
            // Filling the second queue slot here would fetch the successor's
            // extension before both longword write phases and add one bus slot
            // to forms such as MOVE.L #imm,(d16,An).
            if (_prefetchCount == 0)
            {
                _prefetchAddress = State.ProgramCounter;
                TopUpPrefetchOne();
            }

            if (sampleIplBeforeWrite && !UsesFormatWordExceptionFrames)
            {
                SampleM68000IplAtQueuedOpcode();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PrefetchFallthroughAfterMemoryWriteback(bool requireTransferRetirementEdge = false)
        {
            if ((State.ProgramCounter & 1) != 0)
            {
                return;
            }

            if (_prefetchCount == 0)
            {
                _prefetchAddress = State.ProgramCounter;
            }

            if (_prefetchAddress == State.ProgramCounter)
            {
                var readyCycle = TopUpPrefetchOne(
                    out _,
                    M68kInstructionFetchPublicationPhase.CommittedMemoryWritebackSuccessor,
                    long.MinValue,
                    CaptureInstructionFetchPublicationContext());
                if (requireTransferRetirementEdge && _m68000BusCycleTiming is { } busTiming)
                    readyCycle = Math.Max(readyCycle, _cpuBusCycle - busTiming.M68000BusCycleStartDelay);
                _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, readyCycle);
            }

            _skipRetirePrefetchTopUp = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CommitStartedConditionalBranchFallthroughPrefetch()
        {
            if (_m68000BusCycleTiming == null ||
                !_hasPendingPrefetch ||
                !_pendingPrefetchAddressPhaseIssued ||
                _prefetchCount >= 2 ||
                _prefetchAddress != State.ProgramCounter ||
                _pendingPrefetchAddress != unchecked(
                    _prefetchAddress + (uint)(_prefetchCount * 2)))
            {
                return;
            }

            // The predecessor selected this fall-through word before Bcc
            // redirected the queue. Once its address phase has begun, the
            // transfer belongs to the physical bus even though the fetched
            // value will be discarded. Promote only that existing request;
            // future look-ahead work remains cancellable.
            var pendingInternalCycles = _pendingInternalCycles;
            _pendingInternalCycles = 0;
            try
            {
                var readyCycle = TopUpPrefetchOne(
                    out _,
                    M68kInstructionFetchPublicationPhase.RetirementQueue,
                    _pendingPrefetchRetirementFloor,
                    _pendingPrefetchPublicationContext,
                    commitPendingSuccessor: true);
                _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, readyCycle);
                // The branch redirect starts from the frozen completion edge of
                // the already-started fall-through transfer.  Keeping the old
                // architectural cursor here would let the target address phase
                // overlap that transfer and make it eligible one chip slot early.
                State.Cycles = Math.Max(State.Cycles, readyCycle);
            }
            finally
            {
                _pendingInternalCycles = pendingInternalCycles;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CompleteConditionalBranchFallthrough(bool wordDisplacement)
        {
            if (!wordDisplacement)
            {
                CommitShortConditionalBranchFallthroughPrefetch();
            }
            else if (!_useM68020BriefIndexedAddressing)
            {
                // A wait on the first fall-through fetch can push the second
                // past the nominal retirement cycle of a non-taken Bcc.W.
                CommitRequiredSequentialFinalPrefetch(
                    sampleIplBeforeFetch: true,
                    requireTransferRetirementEdge: true);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CommitShortConditionalBranchFallthroughPrefetch()
        {
            if (_prefetchCount == 0)
            {
                _prefetchAddress = State.ProgramCounter;
                var selectedReadyCycle = TopUpPrefetchOne(
                    out _,
                    M68kInstructionFetchPublicationPhase.Required,
                    long.MinValue,
                    CaptureInstructionFetchPublicationContext(),
                    commitPendingSuccessor: false);
                _cpuRetireBusCycle = Math.Max(
                    _cpuRetireBusCycle,
                    selectedReadyCycle);
            }

            SampleM68000IplBeforeSequentialRefill();

            if (_prefetchCount < 2)
            {
                var publicationContext = CaptureInstructionFetchPublicationContext() with
                {
                    PredecessorToken = _prefetchTimingToken0,
                    RequiresIrcGap = _prefetchTimingToken0 != 0
                };
                var readyCycle = TopUpPrefetchOne(
                    out _,
                    M68kInstructionFetchPublicationPhase.Required,
                    long.MinValue,
                    publicationContext);
                _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, readyCycle);
            }

            _skipRetirePrefetchTopUp = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SampleM68000IplBeforeSequentialRefill(bool immediate = false)
        {
            if (_pendingInternalCycles != 0)
            {
                State.Cycles += _pendingInternalCycles;
                _pendingInternalCycles = 0;
            }

            if (_useM68020BriefIndexedAddressing ||
                _instructionInterruptSampleCycle != long.MinValue ||
                _prefetchCount == 0 ||
                _prefetchAddress != State.ProgramCounter)
            {
                return;
            }

            var selectedReadyCycle = _prefetchCompletedCycle0;
            State.Cycles = Math.Max(State.Cycles, selectedReadyCycle);
            _cpuRetireBusCycle = Math.Max(
                _cpuRetireBusCycle,
                selectedReadyCycle);
            var timingToken = State.Cycles == selectedReadyCycle
                ? _prefetchTimingToken0
                : 0;
            _instructionInterruptSample = new M68000InterruptSample(State.Cycles, timingToken, Immediate: immediate);
            RegisterDeferredInterruptSamples();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool M68000MoveRefillsAfterAbsoluteLongWrite(
            int sourceMode, int sourceRegister, int destinationMode, int destinationRegister, M68kOperandSize size)
            => destinationMode == 7 && destinationRegister == 1 && _m68000BusCycleTiming is not null &&
                sourceMode >= 2 && !(sourceMode == 7 && sourceRegister == 4) &&
                (size == M68kOperandSize.Long ? !_useM68020BriefIndexedAddressing : !UsesFormatWordExceptionFrames);

        private void CompleteM68000MovePrefetchAfterAbsoluteLongWrite(bool sampleIplAfterWriteback)
        {
            // These forms use the queued low address word without a replacement fetch.
            // Both instruction queue words are fetched after the writeback.
            if (sampleIplAfterWriteback || UsesFormatWordExceptionFrames)
                SampleM68000IplAtCurrentBusPhase(immediate: UsesFormatWordExceptionFrames);
            PrefetchFallthroughAfterMemoryWriteback();
            CommitRequiredSequentialFinalPrefetch(requireTransferRetirementEdge: true);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsTimedM68000LongMove(M68kOperandSize size)
            => size == M68kOperandSize.Long && _m68000BusCycleTiming is not null &&
                !UsesFormatWordExceptionFrames && !_useM68020BriefIndexedAddressing;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool PrepareM68000MoveDestination(int sourceMode, int destinationMode, M68kOperandSize size)
        {
            if (destinationMode == 6 && _m68000BusCycleTiming is { } busTiming &&
                !UsesFormatWordExceptionFrames && !_useM68020BriefIndexedAddressing &&
                (size is M68kOperandSize.Word or M68kOperandSize.Long || sourceMode == 0))
            {
                // Word memory sources must retain these clocks after their completed read,
                // including DTACK waits; the nominal instruction floor cannot place them.
                AdvanceM68000InternalCyclesAfterBusTransfer(busTiming, 2);
            }
            else if (destinationMode == 4 && IsTimedM68000LongMove(size))
            {
                if (sourceMode < 2)
                    SampleM68000IplAtCurrentBusPhase();
                PrefetchFallthroughAfterMoveSourceRead();
                return true;
            }
            return false;
        }

        private enum M68000LongMoveIplSample
        {
            None,
            BetweenWrites,
            AfterWrites,
            ImmediatelyAfterWrites
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private M68000LongMoveIplSample GetM68000LongMoveIplSample(
            M68kOperandSize size, int sourceMode, int sourceRegister, int destinationMode, int destinationRegister)
        {
            if (!IsTimedM68000LongMove(size))
                return M68000LongMoveIplSample.None;

            var memorySource = sourceMode >= 2 && !(sourceMode == 7 && sourceRegister == 4);
            return destinationMode switch
            {
                7 when destinationRegister == 0 => M68000LongMoveIplSample.BetweenWrites,
                7 when destinationRegister == 1 => memorySource
                    ? M68000LongMoveIplSample.ImmediatelyAfterWrites
                    : M68000LongMoveIplSample.AfterWrites,
                2 when sourceMode == 7 && sourceRegister == 1 => M68000LongMoveIplSample.AfterWrites,
                2 or 5 or 6 when memorySource => M68000LongMoveIplSample.BetweenWrites,
                _ => M68000LongMoveIplSample.None
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool MoveDestinationHasExtensionWord(int mode, int register)
            => mode is 5 or 6 || (mode == 7 && register <= 1);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int GetMoveSourcePrefetchCount(int mode, int register, M68kOperandSize size)
        {
            if (mode is 5 or 6)
            {
                return 1;
            }

            if (mode != 7)
            {
                return 0;
            }

            return register switch
            {
                0 or 2 or 3 => 1,
                1 => 2,
                4 => size == M68kOperandSize.Long ? 2 : 1,
                _ => 0
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool PrepareMoveSourceRead(
            int sourceMode, int sourceRegister, int destinationMode, M68kOperandSize size, uint sourceAddress)
        {
            var timedLongMemory = PrepareM68000LongMemoryOperand(sourceMode, sourceRegister, size);
            var sampleIplBetweenWords = timedLongMemory && destinationMode is 0 or 1 or 4;
            if (sourceMode == 4 && size is M68kOperandSize.Byte or M68kOperandSize.Word &&
                _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames)
            {
                // The 68000 forms the decremented address before requesting the source.
                AddPendingInternalCycles(2);
            }

            var extensionWordCount = GetMoveSourcePrefetchCount(sourceMode, sourceRegister, size);
            if (extensionWordCount <= 0)
            {
                // Register MOVEA polls IPL after selecting the next opcode and
                // before refilling IRC. Keep the sample on the queued word.
                if (destinationMode == 1 && sourceMode <= 1)
                    SampleM68000IplAtQueuedOpcode();
                return sampleIplBetweenWords;
            }

            var indexedSource = sourceMode == 6 || (sourceMode == 7 && sourceRegister == 3);
            if (!timedLongMemory && indexedSource && _m68000BusCycleTiming is not null &&
                (!UsesFormatWordExceptionFrames ||
                    (sourceMode == 6 && destinationMode == 4 && size == M68kOperandSize.Byte &&
                        !_useM68020BriefIndexedAddressing)))
            {
                // The indexed address calculation precedes the extension's replacement fetch.
                AddPendingInternalCycles(2);
            }

            if (sourceMode == 7 && sourceRegister == 4 && destinationMode == 4 && IsTimedM68000LongMove(size))
                SampleM68000IplAtCurrentBusPhase(immediate: true);

            PrefetchFallthroughBeforeMemoryWriteback();
            if (sourceMode == 7 && sourceRegister == 4 && size == M68kOperandSize.Long &&
                destinationMode is 2 or 3 && _m68000BusCycleTiming is not null &&
                UsesFormatWordExceptionFrames && !_useM68020BriefIndexedAddressing)
            {
                // MC68010 immediate longword stores through An leave the
                // successor opcode queued and refill IRC after both writes.
                return sampleIplBetweenWords;
            }
            if (sourceMode == 7 && _m68000BusCycleTiming is not null && !UsesFormatWordExceptionFrames)
            {
                if (sourceRegister is 1 or 4 && IsTimedM68000LongMove(size))
                    return sampleIplBetweenWords;
                if (sourceRegister == 3 && destinationMode == 0 && size == M68kOperandSize.Word &&
                    (sourceAddress & 1) == 0)
                    SampleM68000IplAtCurrentBusPhase(immediate: true);
                if (sourceRegister == 1 &&
                    (destinationMode == 0 || destinationMode == 1 && size == M68kOperandSize.Long))
                {
                    // The next opcode is queued. Read the operand before fetching its successor.
                    if (size == M68kOperandSize.Byte)
                        SampleM68000IplAtCurrentBusPhase();
                    return sampleIplBetweenWords;
                }

                if (destinationMode == 3 && sourceRegister == 1 && size == M68kOperandSize.Word)
                {
                    if ((sourceAddress & 1) == 0)
                        SampleM68000IplAtCurrentBusPhase(immediate: true);
                    // The final refill follows the destination write.
                    return false;
                }

                if (destinationMode == 3 && sourceRegister == 4 && size == M68kOperandSize.Long)
                {
                    // Both destination words precede the final refill.
                    return false;
                }
            }

            if (extensionWordCount > 1)
            {
                PrefetchFallthroughBeforeMemoryWriteback();
            }

            return sampleIplBetweenWords;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PrefetchFallthroughAfterMoveSourceRead(
            bool commitPendingSuccessor = true,
            bool sampleIplAfterDataPhase = false)
            => CommitRequiredSequentialFinalPrefetch(
                commitPendingSuccessor,
                sampleIplAfterDataPhase);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CommitRequiredSequentialFinalPrefetch(
            bool commitPendingSuccessor = true,
            bool sampleIplBeforeFetch = false,
            bool requireTransferRetirementEdge = false)
        {
            if ((State.ProgramCounter & 1) != 0)
            {
                return;
            }

            if (_prefetchCount == 0)
            {
                _prefetchAddress = State.ProgramCounter;
            }

            if (_prefetchAddress == State.ProgramCounter)
            {
                // Some MC68000 microsequences poll IPL at the completed data
                // phase before issuing their mandatory final queue refill.
                // Keep that sample attached to the earlier physical phase;
                // completion of the following fetch must not move it.
                if (sampleIplBeforeFetch)
                {
                    SampleM68000IplAtCurrentBusPhase();
                }
                var readyCycle = TopUpPrefetchOne(
                    out _,
                    M68kInstructionFetchPublicationPhase.Required,
                    long.MinValue,
                    CaptureInstructionFetchPublicationContext(),
                    commitPendingSuccessor);

                // Some final reads may overlap retirement after publication;
                // others are synchronous micro-operations whose data phase is
                // part of the instruction itself. Fast-memory publication can
                // precede that physical data edge, while NextBusCycle retains
                // the complete bus tail. Chip transfers normally make the two
                // edges identical.
                var transferRetireCycle = readyCycle;
                if (requireTransferRetirementEdge)
                {
                    var startDelay =
                        _m68000BusCycleTiming?.M68000BusCycleStartDelay ?? 0;
                    transferRetireCycle = Math.Max(
                        transferRetireCycle,
                        _cpuBusCycle - startDelay);
                }
                _cpuRetireBusCycle = Math.Max(
                    _cpuRetireBusCycle,
                    transferRetireCycle);
            }

            _skipRetirePrefetchTopUp = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SampleMoveImmediatePostincrementIpl(
            int sourceMode, int sourceRegister, int destinationMode, M68kOperandSize size)
        {
            // The MC68000 polls before consuming the immediate and issuing
            // its replacement fetch. A later write wait cannot move this poll.
            if (sourceMode == 7 && sourceRegister == 4 && destinationMode == 3 &&
                size is M68kOperandSize.Byte or M68kOperandSize.Word && !UsesFormatWordExceptionFrames)
            {
                SampleM68000IplAtCurrentBusPhase(immediate: true);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SampleMoveIplBeforeWriteback(
            M68kOperandSize size, int sourceMode, int sourceRegister, int destinationMode, uint destinationAddress)
        {
            // The 68000 polls after the successor opcode fetch and alignment check.
            if (destinationMode == 5 && !UsesFormatWordExceptionFrames &&
                (size == M68kOperandSize.Byte ||
                    (size == M68kOperandSize.Word && (destinationAddress & 1) == 0)))
            {
                SampleM68000IplAtCurrentBusPhase(immediate: true);
            }
            else if (size == M68kOperandSize.Long &&
                (destinationMode == 3 || (destinationMode is 2 or 5 or 6 &&
                    (sourceMode < 2 || (sourceMode == 7 && sourceRegister == 4)))))
            {
                // Indirect, displaced and indexed long writes poll here with a
                // register or immediate source. Postincrement also does so with
                // a memory source.
                SampleM68000IplAtCurrentBusPhase(immediate: true);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SampleM68000IplAtCurrentBusPhase(bool immediate = false, bool includeSetupBoundary = false)
        {
            if (_useM68020BriefIndexedAddressing ||
                _instructionInterruptSampleCycle != long.MinValue)
            {
                return;
            }

            _instructionInterruptSample = new M68000InterruptSample(
                _cpuBusReadyCycle,
                _cpuBusReadyTimingToken,
                Immediate: immediate,
                IncludeSetupBoundary: includeSetupBoundary);
            RegisterDeferredInterruptSamples();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SampleM68000IplAtQueuedOpcode()
        {
            if (_useM68020BriefIndexedAddressing ||
                _instructionInterruptSampleCycle != long.MinValue ||
                _prefetchCount == 0 ||
                _prefetchAddress != State.ProgramCounter)
            {
                return;
            }

            // Some instructions poll IPL when they select the queued opcode.
            // Preserve that word's physical identity across deferred replay.
            _instructionInterruptSample = new M68000InterruptSample(
                _prefetchCompletedCycle0,
                _prefetchTimingToken0);
            RegisterDeferredInterruptSamples();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void FillPrefetchSlot(uint address)
        {
            _prefetchAddress = address;
            _prefetchCount = 0;
            TopUpPrefetchOne();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort ReadPrefetchWord(uint address, out long completedCycle, out bool deferredEligible)
            => ReadPrefetchWord(
                address,
                out completedCycle,
                out deferredEligible,
                out _);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort ReadPrefetchWord(
            uint address,
            out long completedCycle,
            out bool deferredEligible,
            out long requestedCycle,
            M68kInstructionFetchPublicationPhase publicationPhase = M68kInstructionFetchPublicationPhase.Required,
            long retirementFloor = long.MinValue,
            in M68kInstructionFetchPublicationContext publicationContext = default,
            bool addressPhaseAlreadyIssued = false,
            long issuedAddressPhaseEarliestCycle = 0)
        {
            var busAddress = GetCpuBusAddress(address);
            var cycle = addressPhaseAlreadyIssued
                ? Math.Max(issuedAddressPhaseEarliestCycle, _cpuBusCycle)
                : BeginPrefetchBusAccessCycle();
            requestedCycle = cycle;
            var value = ReadInstructionFetchWord(
                busAddress,
                ref cycle,
                out deferredEligible,
                publicationPhase,
                retirementFloor,
                in publicationContext);
            var timing = GetM68000BusAccessTiming(
                busAddress,
                M68kOperandSize.Word,
                M68kBusAccessKind.CpuInstructionFetch,
                isWrite: false,
                requestedCycle,
                cycle);
            _cpuBusCycle = timing.NextBusCycle;
            _cpuBusReadyCycle = timing.ReadyCycle;
            if (_deferredCpuBusBatchExecutionActive && deferredEligible)
            {
                _cpuBusReadyTimingToken = _deferredCpuInstructionTiming?
                    .CaptureDeferredCpuInstructionFetchTimingToken() ?? 0;
            }
            completedCycle = timing.ReadyCycle;
            if (_cpuBusPhaseTrace != null)
            {
                RecordCpuBusPhase(
                    busAddress,
                    M68kOperandSize.Word,
                    requestedCycle,
                    timing.ReadyCycle,
                    M68kBusAccessKind.CpuInstructionFetch,
                    isWrite: false);
            }
            return value;
        }

        private ushort ReadInstructionFetchWord(
            uint address,
            ref long cycle,
            out bool deferredEligible,
            M68kInstructionFetchPublicationPhase publicationPhase = M68kInstructionFetchPublicationPhase.Required,
            long retirementFloor = long.MinValue,
            in M68kInstructionFetchPublicationContext publicationContext = default)
        {
            if (_instructionFetchWindowBus != null)
            {
                var bus = _instructionFetchWindowBus;
                if (!_instructionFetchWindow.ContainsWord(address) &&
                    (!TryGetInstructionFetchWindow(bus, address, out _instructionFetchWindow) ||
                    !_instructionFetchWindow.ContainsWord(address)))
                {
                    deferredEligible = false;
                    return _bus.ReadWord(address, ref cycle, M68kBusAccessKind.CpuInstructionFetch);
                }

                deferredEligible =
                    _deferredCpuInstructionTiming?.IsDeferredCpuBusBatchEligibleInstructionFetchWindow(
                        in _instructionFetchWindow) == true;
                return bus.ReadInstructionFetchWindowWord(
                    in _instructionFetchWindow,
                    address,
                    ref cycle,
                    publicationPhase,
                    retirementFloor,
                    in publicationContext);
            }

            deferredEligible = false;
            return _bus.ReadWord(address, ref cycle, M68kBusAccessKind.CpuInstructionFetch);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ThrowOddInstructionFetchAddress(uint address)
        {
            var cycle = BeginCpuBusAccessCycle();
            _deferredCpuInstructionTiming?.FlushDeferredCpuInstructionTiming(ref cycle);
            State.Cycles = Math.Max(State.Cycles, cycle);
            _cpuBusCycle = Math.Max(_cpuBusCycle, cycle);
            _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, cycle);
            _addressErrorInstructionWord = null;
            _addressErrorIsWriteOverride = null;
            RaiseAddressError(address, isWrite: false, M68kBusAccessKind.CpuInstructionFetch);
            throw M68kAddressErrorException.Instance;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryGetInstructionFetchWindow(
            IM68kInstructionFetchWindowBus bus,
            uint address,
            out M68kInstructionFetchWindow window)
        {
            if (bus.TryGetInstructionFetchWindow(address, out window))
            {
                return true;
            }

            window = M68kInstructionFetchWindow.Empty;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint GetCpuBusAddress(uint address)
            => _useM68020BriefIndexedAddressing ? address : address & 0x00FF_FFFFu;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private byte ReadByte(uint address, bool sampleIplOnReadWait = false)
        {
            var busAddress = GetCpuBusAddress(address);
            var cycle = BeginCpuBusAccessCycle();
            var requestedCycle = cycle;
            var value = TCpuDataAccess.ReadByte(_typedBus, busAddress, ref cycle);
            CompleteRequiredCpuBusAccess(
                busAddress,
                M68kOperandSize.Byte,
                M68kBusAccessKind.CpuDataRead,
                isWrite: false,
                requestedCycle,
                cycle);
            if (sampleIplOnReadWait)
                SampleM68000IplOnOperandWait(requestedCycle, cycle);
            RecordCpuBusPhase(
                busAddress,
                M68kOperandSize.Byte,
                requestedCycle,
                cycle,
                M68kBusAccessKind.CpuDataRead,
                isWrite: false);
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected ushort ReadWord(uint address, bool sampleIplOnReadWait = false)
        {
            if (!_useM68020BriefIndexedAddressing && (address & 1) != 0)
            {
                ThrowOddAddressAccess(address, isWrite: false, _dataReadFaultAccessKind, useDataAccessStackedProgramCounter: true);
            }

            var busAddress = GetCpuBusAddress(address);
            var cycle = BeginCpuBusAccessCycle();
            var requestedCycle = cycle;
            var value = TCpuDataAccess.ReadWord(_typedBus, busAddress, ref cycle);
            CompleteRequiredCpuBusAccess(
                busAddress,
                M68kOperandSize.Word,
                M68kBusAccessKind.CpuDataRead,
                isWrite: false,
                requestedCycle,
                cycle);
            if (sampleIplOnReadWait)
                SampleM68000IplOnOperandWait(requestedCycle, cycle);
            RecordCpuBusPhase(
                busAddress,
                M68kOperandSize.Word,
                requestedCycle,
                cycle,
                M68kBusAccessKind.CpuDataRead,
                isWrite: false);
            return value;
        }

        private void SampleM68000IplOnOperandWait(long requestedCycle, long completedCycle)
        {
            var slot = _m68000BusCycleTiming!.M68000BusCycleStartDelay;
            if (slot != 2 || _cpuBusCycle != completedCycle + slot ||
                completedCycle - requestedCycle < 2 * slot)
            {
                return;
            }

            // The grant is one slot before data ready. A stretched
            // operand-phase poll sees the pin at the last denied slot.
            _instructionInterruptSample = new M68000InterruptSample(
                completedCycle - 2 * slot, Immediate: true);
            RegisterDeferredInterruptSamples();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected uint ReadLong(uint address, bool splitLongword = false)
        {
            if (!_useM68020BriefIndexedAddressing && (address & 1) != 0)
            {
                PrepareM68010LongMoveFault(address, 0, 0);
                ThrowOddAddressAccess(address, isWrite: false, _dataReadFaultAccessKind, useDataAccessStackedProgramCounter: true);
            }
            if (splitLongword || (!_useM68020BriefIndexedAddressing && GetCpuBusAddress(address) == 0x00fffffe))
            {
                var high = ReadWord(address);
                return ((uint)high << 16) | ReadWord(unchecked(address + 2));
            }

            var busAddress = GetCpuBusAddress(address);
            var cycle = BeginCpuBusAccessCycle();
            var requestedCycle = cycle;
            var value = TCpuDataAccess.ReadLong(_typedBus, busAddress, ref cycle);
            CompleteRequiredCpuBusAccess(
                busAddress,
                M68kOperandSize.Long,
                M68kBusAccessKind.CpuDataRead,
                isWrite: false,
                requestedCycle,
                cycle);
            RecordCpuBusPhase(
                busAddress,
                M68kOperandSize.Long,
                requestedCycle,
                cycle,
                M68kBusAccessKind.CpuDataRead,
                isWrite: false);
            return value;
        }

        private uint ReadLongWithIplSampleBetweenWords(uint address, bool immediateIpl = false)
        {
            var high = ReadWord(address);
            SampleM68000IplAtCurrentBusPhase(immediate: immediateIpl);
            var low = ReadWord(address + 2);
            return ((uint)high << 16) | low;
        }

        private uint ReadLongDescending(uint address, bool sampleIplBetweenWords = false)
        {
            var low = ReadWord(address + 2);
            if (sampleIplBetweenWords)
            {
                SampleM68000IplAtCurrentBusPhase(immediate: true);
            }
            var high = ReadWord(address);
            return ((uint)high << 16) | low;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteByte(uint address, byte value)
        {
            var busAddress = GetCpuBusAddress(address);
            var cycle = BeginCpuBusAccessCycle();
            var requestedCycle = cycle;
            TCpuDataAccess.WriteByte(_typedBus, busAddress, value, ref cycle);
            CompleteRequiredCpuBusAccess(
                busAddress,
                M68kOperandSize.Byte,
                M68kBusAccessKind.CpuDataWrite,
                isWrite: true,
                requestedCycle,
                cycle);
            RecordCpuBusPhase(
                busAddress,
                M68kOperandSize.Byte,
                requestedCycle,
                cycle,
                M68kBusAccessKind.CpuDataWrite,
                isWrite: true);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteTasByte(uint address, byte value)
        {
            var busAddress = GetCpuBusAddress(address);
            var cycle = BeginCpuBusAccessCycle();
            var requestedCycle = cycle;
            TCpuDataAccess.WriteTasByte(_typedBus, busAddress, value, ref cycle);
            CompleteRequiredCpuBusAccess(
                busAddress,
                M68kOperandSize.Byte,
                M68kBusAccessKind.CpuDataWrite,
                isWrite: true,
                requestedCycle,
                cycle);
            RecordCpuBusPhase(
                busAddress,
                M68kOperandSize.Byte,
                requestedCycle,
                cycle,
                M68kBusAccessKind.CpuDataWrite,
                isWrite: true);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteWord(uint address, ushort value, bool sampleIplOnWriteWait = false)
        {
            if (!_useM68020BriefIndexedAddressing && (address & 1) != 0)
            {
                ThrowOddAddressAccess(address, isWrite: true, M68kBusAccessKind.CpuDataWrite, dataOutput: value);
            }

            var busAddress = GetCpuBusAddress(address);
            var cycle = BeginCpuBusAccessCycle();
            var requestedCycle = cycle;
            TCpuDataAccess.WriteWord(_typedBus, busAddress, value, ref cycle);
            CompleteRequiredCpuBusAccess(
                busAddress,
                M68kOperandSize.Word,
                M68kBusAccessKind.CpuDataWrite,
                isWrite: true,
                requestedCycle,
                cycle);
            if (sampleIplOnWriteWait)
                SampleM68000IplOnOperandWait(requestedCycle, cycle);
            RecordCpuBusPhase(
                busAddress,
                M68kOperandSize.Word,
                requestedCycle,
                cycle,
                M68kBusAccessKind.CpuDataWrite,
                isWrite: true);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteLong(uint address, uint value, M68000LongMoveIplSample moveIplSample = M68000LongMoveIplSample.None)
        {
            if (!_useM68020BriefIndexedAddressing && (address & 1) != 0)
            {
                PrepareM68010LongMoveFault(address, value, 2);
                ThrowOddAddressAccess(address, isWrite: true, M68kBusAccessKind.CpuDataWrite, dataOutput: (ushort)(value >> 16));
            }
            if (moveIplSample != M68000LongMoveIplSample.None ||
                (!_useM68020BriefIndexedAddressing && GetCpuBusAddress(address) == 0x00fffffe))
            {
                WriteWord(address, (ushort)(value >> 16));
                var sampleIplBetweenWrites = moveIplSample == M68000LongMoveIplSample.BetweenWrites &&
                    _instructionInterruptSampleCycle == long.MinValue;
                if (sampleIplBetweenWrites)
                    SampleM68000IplAtCurrentBusPhase(immediate: true);
                WriteWord(unchecked(address + 2), (ushort)value, sampleIplOnWriteWait: sampleIplBetweenWrites);
                if (moveIplSample is M68000LongMoveIplSample.AfterWrites or M68000LongMoveIplSample.ImmediatelyAfterWrites)
                {
                    // This poll uses the physical write completion. The pin can
                    // meet its setup time exactly at this boundary.
                    SampleM68000IplAtCurrentBusPhase(
                        immediate: moveIplSample == M68000LongMoveIplSample.ImmediatelyAfterWrites,
                        includeSetupBoundary: moveIplSample == M68000LongMoveIplSample.AfterWrites);
                }
                return;
            }

            var busAddress = GetCpuBusAddress(address);
            var cycle = BeginCpuBusAccessCycle();
            var requestedCycle = cycle;
            TCpuDataAccess.WriteLong(_typedBus, busAddress, value, ref cycle);
            CompleteRequiredCpuBusAccess(
                busAddress,
                M68kOperandSize.Long,
                M68kBusAccessKind.CpuDataWrite,
                isWrite: true,
                requestedCycle,
                cycle);
            RecordCpuBusPhase(
                busAddress,
                M68kOperandSize.Long,
                requestedCycle,
                cycle,
                M68kBusAccessKind.CpuDataWrite,
                isWrite: true);
        }

        private void WriteLongDescending(uint address, uint value)
        {
            var faultContext = _bus as M68040LogicalBus;
            faultContext?.BeginDescendingLongWrite(address, value);
            try
            {
                if ((address & 1) != 0) PrepareM68010LongMoveFault(address, value, 4);
                WriteWord(address + 2, (ushort)value);
                WriteWord(address, (ushort)(value >> 16));
            }
            finally { faultContext?.EndDescendingLongWrite(); }
        }

        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ThrowOddAddressAccess(
            uint address,
            bool isWrite,
            M68kBusAccessKind accessKind,
            bool useDataAccessStackedProgramCounter = false,
            ushort dataOutput = 0)
        {
            var faultCycle = BeginCpuBusAccessCycle();
            _deferredCpuInstructionTiming?.FlushDeferredCpuInstructionTiming(ref faultCycle);
            State.Cycles = faultCycle;
            _cpuBusCycle = faultCycle;
            _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, faultCycle);
            RaiseAddressError(address, isWrite, accessKind, useDataAccessStackedProgramCounter, dataOutput);
            throw M68kAddressErrorException.Instance;
        }

        protected void PushWord(ushort value)
        {
            State.SetActiveStackPointer(State.A[7] - 2);
            WriteWord(State.A[7], value);
        }

        protected void PushLong(uint value)
        {
            State.SetActiveStackPointer(State.A[7] - 4);
            WriteLongDescending(State.A[7], value);
        }

        private void PushLongHighWordFirst(uint value)
        {
            var stackAddress = unchecked(State.A[7] - 4);
            State.SetActiveStackPointer(stackAddress);
            WriteWord(stackAddress, (ushort)(value >> 16));
            WriteWord(unchecked(stackAddress + 2), (ushort)value);
        }

        protected ushort PullWord()
        {
            var value = ReadWord(State.A[7]);
            State.SetActiveStackPointer(State.A[7] + 2);
            return value;
        }

        private uint PullLong(bool splitLongword = false)
        {
            var value = ReadLong(State.A[7], splitLongword);
            State.SetActiveStackPointer(State.A[7] + 4);
            return value;
        }

        private void CommitIssuedPendingPrefetch()
        {
            if (!_hasPendingPrefetch ||
                !_pendingPrefetchAddressPhaseIssued)
            {
                return;
            }

            var queueTailAddress = unchecked(
                _prefetchAddress + (uint)(_prefetchCount * 2));
            if (_prefetchCount < 2 &&
                _pendingPrefetchAddress == queueTailAddress)
            {
                var readyCycle = TopUpPrefetchOne(
                    out _,
                    M68kInstructionFetchPublicationPhase.Required,
                    long.MinValue,
                    CaptureInstructionFetchPublicationContext(),
                    commitPendingSuccessor: true);
                _cpuRetireBusCycle = Math.Max(
                    _cpuRetireBusCycle,
                    readyCycle);
                return;
            }

            // A redirect or another CPU bus claimant cannot cancel an address
            // phase that has already started. Complete that physical transfer
            // from its frozen earliest grant, but discard the word when the
            // two-entry queue has no matching destination.
            var address = _pendingPrefetchAddress;
            var earliestCycle = _pendingPrefetchEarliestCycle;
            var publicationPhase = _pendingPrefetchPublicationPhase;
            var retirementFloor = _pendingPrefetchRetirementFloor;
            var publicationContext = _pendingPrefetchPublicationContext;
            _hasPendingPrefetch = false;
            _pendingPrefetchAddress = 0;
            _pendingPrefetchEarliestCycle = 0;
            _pendingPrefetchPublicationPhase =
                M68kInstructionFetchPublicationPhase.Required;
            _pendingPrefetchRetirementFloor = long.MinValue;
            _pendingPrefetchPublicationContext = default;
            _pendingPrefetchVirtualRequestedCycle = 0;
            _pendingPrefetchBlocksInstructionEntry = false;
            _pendingPrefetchAddressPhaseIssued = false;

            _ = ReadPrefetchWord(
                address,
                out var completedCycle,
                out _,
                out _,
                publicationPhase,
                retirementFloor,
                in publicationContext,
                addressPhaseAlreadyIssued: true,
                issuedAddressPhaseEarliestCycle: earliestCycle);
            _cpuRetireBusCycle = Math.Max(
                _cpuRetireBusCycle,
                completedCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long BeginCpuBusAccessCycle()
        {
            CommitIssuedPendingPrefetch();
            var cycle = State.Cycles;
            if (_pendingInternalCycles != 0)
            {
                cycle += _pendingInternalCycles;
                _pendingInternalCycles = 0;
                State.Cycles = cycle;
            }

            if (_nextCpuDataAccessDelayCycles != 0)
            {
                cycle += _nextCpuDataAccessDelayCycles;
                _nextCpuDataAccessDelayCycles = 0;
            }

            if (_m68000BusCycleTiming != null)
            {
                cycle += _m68000BusCycleTiming.M68000BusCycleStartDelay;
            }

            return cycle < _cpuBusCycle ? _cpuBusCycle : cycle;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void DelayNextCpuDataAccess(int cycles)
            => _nextCpuDataAccessDelayCycles = cycles;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long BeginPrefetchBusAccessCycle()
        {
            var cycle = State.Cycles;
            if (_pendingInternalCycles != 0)
            {
                cycle += _pendingInternalCycles;
                _pendingInternalCycles = 0;
            }

            if (_m68000BusCycleTiming != null)
            {
                cycle += _m68000BusCycleTiming.M68000BusCycleStartDelay;
            }

            return cycle < _cpuBusCycle ? _cpuBusCycle : cycle;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CompleteCpuBusAccess(long completedCycle)
        {
            _cpuBusCycle = completedCycle;
            _cpuBusReadyCycle = completedCycle;
            if (_cpuRetireBusCycle < completedCycle)
            {
                _cpuRetireBusCycle = completedCycle;
            }

            State.Cycles = completedCycle;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CompleteRequiredCpuBusAccess(
            uint address,
            M68kOperandSize size,
            M68kBusAccessKind accessKind,
            bool isWrite,
            long requestedCycle,
            long completedCycle)
        {
            var timing = GetM68000BusAccessTiming(
                address,
                size,
                accessKind,
                isWrite,
                requestedCycle,
                completedCycle);
            _cpuBusCycle = timing.NextBusCycle;
            _cpuBusReadyCycle = timing.ReadyCycle;
            if (_cpuRetireBusCycle < timing.ReadyCycle)
            {
                _cpuRetireBusCycle = timing.ReadyCycle;
            }

            State.Cycles = timing.ReadyCycle;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private M68000BusAccessTiming GetM68000BusAccessTiming(
            uint address,
            M68kOperandSize size,
            M68kBusAccessKind accessKind,
            bool isWrite,
            long requestedCycle,
            long completedCycle)
            => _m68000BusCycleTiming?.GetM68000BusAccessTiming(
                address,
                size,
                accessKind,
                isWrite,
                requestedCycle,
                completedCycle) ??
                new M68000BusAccessTiming(completedCycle, completedCycle);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RecordCpuBusPhase(
            uint address,
            M68kOperandSize size,
            long requestedCycle,
            long completedCycle,
            M68kBusAccessKind accessKind,
            bool isWrite)
        {
            var trace = _cpuBusPhaseTrace;
            if (trace == null)
            {
                return;
            }

            if (_m68000BusCycleTiming != null &&
                accessKind != M68kBusAccessKind.CpuInterruptAcknowledge)
            {
                requestedCycle -= _m68000BusCycleTiming.M68000BusCycleStartDelay;
            }

            var phase = new M68kCpuBusPhase(
                _activeInstructionProgramCounter,
                _instructionCycleStart,
                _instructionEntryBusCycle,
                _instructionEntryPrefetchCount,
                _instructionEntryReadyCycle0,
                _instructionEntryReadyCycle1,
                address,
                size,
                requestedCycle,
                completedCycle,
                accessKind,
                isWrite,
                State.StatusRegister);
            trace.RecordCpuBusPhase(in phase);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddCycles(int cycles)
        {
            System.Diagnostics.Debug.Assert(cycles > 0, "MC68000 cycle increments must be positive.");
            if (_instructionCycleFloorActive)
            {
                _instructionCycleFloor = Math.Max(_instructionCycleFloor, _instructionCycleStart + cycles);
                return;
            }

            State.Cycles += cycles;
        }

        /// <summary>
        /// Branchless cycle accumulation for use within instruction execution only.
        /// Caller guarantees <see cref="_instructionCycleFloorActive"/> is true.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected void AddInstructionCycles(int cycles)
        {
            System.Diagnostics.Debug.Assert(cycles > 0, "MC68000 cycle increments must be positive.");
            System.Diagnostics.Debug.Assert(
                _instructionCycleFloorActive,
                "AddInstructionCycles may only be called while an instruction cycle floor is active.");
            _instructionCycleFloor = Math.Max(_instructionCycleFloor, _instructionCycleStart + cycles);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddInstructionCyclesFromBase(long baseCycle, int cycles)
        {
            System.Diagnostics.Debug.Assert(cycles > 0, "MC68000 cycle increments must be positive.");
            if (_instructionCycleFloorActive)
            {
                _instructionCycleFloor = Math.Max(_instructionCycleFloor, baseCycle + cycles);
                return;
            }

            State.Cycles = Math.Max(State.Cycles, baseCycle) + cycles;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddPendingInternalCycles(int cycles)
        {
            System.Diagnostics.Debug.Assert(cycles >= 0, "MC68000 pending cycle increments must be non-negative.");
            _pendingInternalCycles += cycles;
        }

        private void AdvanceM68000InternalCyclesAfterBusTransfer(IM68000BusCycleTiming busTiming, int cycles)
        {
            FlushDeferredCpuTimingBoundary();
            // A fast fetch can publish its word before the transfer ends.
            State.Cycles = Math.Max(State.Cycles, _cpuBusCycle - busTiming.M68000BusCycleStartDelay) + cycles;
        }

        private void AddInternalNoBusInstructionCycles(
            int instructionCycles,
            int internalCycles,
            M68kInternalNoBusWindowKind kind)
        {
            AddInstructionCycles(instructionCycles);
            if (internalCycles <= 0 ||
                _deferredCpuInstructionTiming is not { IsInternalNoBusWindowEnabled: true })
            {
                return;
            }

            var currentCycle = Math.Max(State.Cycles, _cpuRetireBusCycle);
            var availableNoBusCycles = (int)Math.Min(
                int.MaxValue,
                Math.Max(0, (_instructionCycleStart + instructionCycles) - currentCycle - EstimatePrefetchTopUpCycles()));
            var latestNoBusCycles = Math.Min(
                internalCycles,
                availableNoBusCycles);
            if (latestNoBusCycles <= 0)
            {
                return;
            }

            if (_deferredCpuInstructionTiming.TryAdvanceInternalNoBusWindow(
                State,
                currentCycle,
                latestNoBusCycles,
                kind))
            {
                AddPendingInternalCycles(latestNoBusCycles);
            }
        }

        private int EstimatePrefetchTopUpCycles()
        {
            if ((State.ProgramCounter & 1) != 0)
            {
                return 0;
            }

            if (_prefetchCount == 0)
            {
                return 8;
            }

            return _prefetchAddress == State.ProgramCounter
                ? (2 - _prefetchCount) * 4
                : 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AllowInstructionRetireAtCycleFloor()
        {
            System.Diagnostics.Debug.Assert(
                _instructionCycleFloorActive,
                "Instruction retire overlap may only be applied while an instruction cycle floor is active.");
            if (_cpuRetireBusCycle > _instructionCycleFloor)
            {
                _cpuRetireBusCycle = _instructionCycleFloor;
            }

            if (State.Cycles > _instructionCycleFloor)
            {
                State.Cycles = _instructionCycleFloor;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void BeginInstructionCycleFloor(long startCycle)
        {
            _m68010LongMovePending = false;
            // MC68000 UM 6.3.8: sample before executing, not from the resulting SR.
            _instructionTracePending = ArchitecturalTraceEnabled && (State.StatusRegister & M68kCpuState.Trace) != 0;
            // Reaching the next instruction proves that any previous DBcc
            // transition was consumed normally rather than by an interrupt.
            _exceptionEntryNotBeforeCycle = 0;
            _instructionCycleFloorActive = true;
            _instructionCycleStart = startCycle;
            _instructionEntryBusCycle = _cpuBusCycle;
            _instructionEntryPrefetchCount = _prefetchCount;
            _instructionEntryReadyCycle0 = _prefetchCompletedCycle0;
            _instructionEntryReadyCycle1 = _prefetchCompletedCycle1;
            _instructionEntryTimingToken0 = _prefetchTimingToken0;
            _instructionEntryTimingToken1 = _prefetchTimingToken1;
            _nextInstructionFollowsExpiredDbcc = false;
            _instructionInterruptSampleCycle = long.MinValue;
            RegisterDeferredInterruptSamples();
            _instructionCycleFloor = startCycle;
            _cpuBusCycle = Math.Max(_cpuBusCycle, startCycle);
            _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, startCycle);
            _pendingInternalCycles = 0;
            _consumeWithoutPrefetch = false;
            _nextCpuDataAccessDelayCycles = 0;
            _instructionDeferredCpuTimingDependencyToken = 0;
            _instructionDeferredCpuTimingDependencyVirtualReadyCycle = -1;
            _instructionFetchPublicationGroup++;
            _deferredCpuInstructionTimingStarted = _deferredCpuBusBatchExecutionActive;
            if (_deferredCpuInstructionTimingStarted)
            {
                _deferredCpuInstructionTiming!.BeginDeferredCpuInstructionTiming(startCycle);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int CompleteSequentialPlannedInstruction(long startCycle)
        {
            PrepareInstructionRetirement();
            AppendSequentialPlannedPrefetchWord();
            return PublishInstructionRetirement(startCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int CompletePrefetchHandledPlannedInstruction(long startCycle)
        {
            PrepareInstructionRetirement();
            System.Diagnostics.Debug.Assert(!_skipRetirePrefetchTopUp);
            return PublishInstructionRetirement(startCycle);
        }

        private int CompleteInstruction(long startCycle)
        {
            PrepareInstructionRetirement();
            if (_skipRetirePrefetchTopUp)
            {
                _skipRetirePrefetchTopUp = false;
            }
            else
            {
                TopUpPrefetchAtRetirement();
            }

            return PublishInstructionRetirement(startCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RegisterDeferredInterruptSamples()
            => RegisterDeferredInterruptSamples(
                _lastInterruptSample.DeferredFetchToken,
                _instructionInterruptSample.DeferredFetchToken);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RegisterDeferredInterruptSamples(in M68000FixedBatchContext context)
            => RegisterDeferredInterruptSamples(
                context.LastInterruptSample.DeferredFetchToken,
                context.InstructionInterruptSample.DeferredFetchToken);

        private void RegisterDeferredInterruptSamples(ulong lastToken, ulong instructionToken)
        {
            var hasSamples = lastToken != 0 || instructionToken != 0;
            if (_deferredCpuInstructionTiming == null ||
                (!hasSamples && !_hasRegisteredDeferredInterruptSamples))
            {
                return;
            }

            _deferredCpuInstructionTiming.RegisterDeferredCpuInterruptSamples(lastToken, instructionToken);
            _hasRegisteredDeferredInterruptSamples = hasSamples;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private M68000InterruptSample ResolveDeferredInterruptSample(M68000InterruptSample sample)
        {
            if (sample.DeferredFetchToken == 0 || _deferredCpuInstructionTiming == null)
            {
                return sample;
            }

            var resolved = _deferredCpuInstructionTiming.GetDeferredCpuInterruptSampleResolution(
                sample.DeferredFetchToken);
            return sample.ResolveDeferredFetch(resolved);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ResolveDeferredInterruptSamples()
        {
            // Without a deferred timing bus, resolution leaves both samples
            // unchanged. Keep its struct temporaries out of hot caller frames.
            if (_deferredCpuInstructionTiming != null)
            {
                ResolveDeferredInterruptSamplesCore();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ResolveDeferredInterruptSamplesCore()
        {
            _lastInterruptSample = ResolveDeferredInterruptSample(_lastInterruptSample);
            _instructionInterruptSample = ResolveDeferredInterruptSample(_instructionInterruptSample);
            RegisterDeferredInterruptSamples();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ResolveDeferredInterruptSamples(ref M68000FixedBatchContext context)
        {
            if (_deferredCpuInstructionTiming != null)
            {
                ResolveDeferredInterruptSamplesCore(ref context);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ResolveDeferredInterruptSamplesCore(ref M68000FixedBatchContext context)
        {
            context.LastInterruptSample = ResolveDeferredInterruptSample(context.LastInterruptSample);
            context.InstructionInterruptSample = ResolveDeferredInterruptSample(context.InstructionInterruptSample);
            RegisterDeferredInterruptSamples(in context);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PrepareInstructionRetirement()
        {
            _pendingInternalCycles = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EnsureInstructionInterruptSample()
        {
            if (_instructionInterruptSampleCycle == long.MinValue)
            {
                _instructionInterruptSample = new M68000InterruptSample(
                    _cpuBusReadyCycle,
                    _cpuBusReadyTimingToken);
                RegisterDeferredInterruptSamples();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int PublishInstructionRetirement(long startCycle)
        {
            EnsureInstructionInterruptSample();
            var completedCycle = Math.Max(_instructionCycleFloor, _cpuRetireBusCycle);
            if (_deferredCpuInstructionTimingStarted)
            {
                if (_deferredCpuInstructionTiming is { IsDeferredCpuBusBatchActive: false })
                {
                    _deferredCpuInstructionTiming.FlushDeferredCpuInstructionTiming(ref completedCycle);
                }

                _deferredCpuInstructionTimingStarted = false;
            }

            _cpuBusCycle = Math.Max(_cpuBusCycle, completedCycle);
            _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, completedCycle);
            if (State.Cycles < completedCycle)
            {
                State.Cycles = completedCycle;
            }

            ResolveDeferredInterruptSamples();
            _lastInterruptSample = _instructionInterruptSample;
            RegisterDeferredInterruptSamples();
            if (_instructionTracePending)
            {
                return CompleteTraceException(startCycle);
            }
            if (_instructionRetirementTrace is { InstructionRetirementTracingEnabled: true })
            {
                var trace = new M68kInstructionRetirementTrace(
                    State.LastInstructionProgramCounter,
                    State.LastOpcode,
                    startCycle,
                    State.Cycles);
                _instructionRetirementTrace.RecordInstructionRetirement(in trace);
            }

            return (int)(State.Cycles - startCycle);
        }

        private int CompleteTraceException(long instructionStartCycle)
        {
            // The instruction (including any group-2 trap) has retired. Start
            // the separate 34-clock exception entry, but publish one retirement
            // and one host instruction boundary for the entire operation.
            BeginInstructionCycleFloor(State.Cycles);
            _instructionTracePending = false;
            State.Stopped = false;
            RaiseException(9, State.ProgramCounter, 34);
            return CompleteInstruction(instructionStartCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void TopUpPrefetch()
        {
            if (ExternalInstructionWordReader is not null) return;
            if ((State.ProgramCounter & 1) != 0)
            {
                return;
            }

            if (_prefetchCount == 0)
            {
                _prefetchAddress = State.ProgramCounter;
            }

            if (_prefetchAddress != State.ProgramCounter)
            {
                return;
            }

            while (_prefetchCount < 2)
            {
                TopUpPrefetchOne();
            }
        }

        protected void RaiseException(int vector, uint stackedProgramCounter, int cycles)
        {
            // Only completed instruction traps are followed by trace. Illegal,
            // privilege, unimplemented and format faults abort the instruction.
            if (vector is not (5 or 6 or 7 or >= 32 and <= 47))
                _instructionTracePending = false;
            FlushDeferredCpuTimingBoundary();

            var savedStatusRegister = State.StatusRegister;
            State.RecordException(vector, stackedProgramCounter, savedStatusRegister);
            State.StatusRegister = (ushort)((savedStatusRegister | M68kCpuState.Supervisor) & ~M68kCpuState.Trace);

            if (TryHandleModelSpecificExceptionFrame(vector, stackedProgramCounter, savedStatusRegister))
            {
                SetProgramCounterAndFlushPrefetch(ReadLong(GetExceptionVectorAddress(vector)));
                AddInstructionCycles(cycles);
                return;
            }

            PushLong(stackedProgramCounter);
            PushWord(savedStatusRegister);
            SetProgramCounterAndFlushPrefetch(ReadLong(GetExceptionVectorAddress(vector)));
            AddInstructionCycles(cycles);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void FlushDeferredCpuTimingBoundary()
        {
            if (_deferredCpuInstructionTiming?.IsDeferredCpuBusBatchActive != true)
            {
                return;
            }

            var boundaryCycle = Math.Max(
                Math.Max(State.Cycles, _cpuRetireBusCycle),
                _instructionCycleFloor);
            _deferredCpuInstructionTiming?.FlushDeferredCpuInstructionTiming(ref boundaryCycle);
            ResolveDeferredInterruptSamples();
            State.Cycles = Math.Max(State.Cycles, boundaryCycle);
            _cpuBusCycle = Math.Max(_cpuBusCycle, boundaryCycle);
            _cpuRetireBusCycle = Math.Max(_cpuRetireBusCycle, boundaryCycle);
        }

        private void RaiseAddressError(
            uint faultAddress,
            bool isWrite,
            M68kBusAccessKind accessKind,
            bool useDataAccessStackedProgramCounter = false,
            ushort dataOutput = 0)
        {
            _instructionTracePending = false;
            if (_processingM68000FamilyAddressError)
            {
                HaltAddressErrorDoubleFault();
                return;
            }
            _processingM68000FamilyAddressError = !_useM68020BriefIndexedAddressing;
            try
            {
                if (TryHandleModelSpecificAddressError(
                    faultAddress,
                    isWrite,
                    accessKind,
                    useDataAccessStackedProgramCounter,
                    dataOutput))
                {
                    if (_processingM68000FamilyAddressError && (State.ProgramCounter & 1) != 0)
                        HaltAddressErrorDoubleFault();
                    AddInstructionCycles(AddressErrorExceptionCycles);
                    return;
                }

                var exceptionCycleBase = Math.Max(Math.Max(State.Cycles, _cpuRetireBusCycle), _instructionCycleFloor);
                var savedStatusRegister = State.StatusRegister;
                var instructionWord = _addressErrorInstructionWord ?? State.LastOpcode;
                var frameIsWrite = _addressErrorIsWriteOverride ?? isWrite;
                var stackedProgramCounter = accessKind == M68kBusAccessKind.CpuInstructionFetch &&
                    !useDataAccessStackedProgramCounter
                    ? State.ProgramCounter
                    : _dataAccessStackedProgramCounter;
                State.RecordException(3, stackedProgramCounter, savedStatusRegister);
                State.StatusRegister = (ushort)((savedStatusRegister | M68kCpuState.Supervisor) & ~M68kCpuState.Trace);
                PushLong(stackedProgramCounter);
                PushWord(savedStatusRegister);
                PushWord(instructionWord);
                PushLong(faultAddress);
                PushWord(CreateBusErrorStatusWord(instructionWord, savedStatusRegister, frameIsWrite, accessKind));
                SetProgramCounterAndFlushPrefetch(ReadLong(0x0000_000C));
                // Handler entry is still part of group-0 exception processing.
                // Detect its odd instruction address before another frame or fetch.
                if (_processingM68000FamilyAddressError && (State.ProgramCounter & 1) != 0) HaltAddressErrorDoubleFault();
                AddInstructionCyclesFromBase(exceptionCycleBase, AddressErrorExceptionCycles);
            }
            finally
            {
                _processingM68000FamilyAddressError = false;
            }
        }

        private void HaltAddressErrorDoubleFault()
        {
            _addressErrorDoubleFaultHalted = true;
            State.Halted = true;
            State.Stopped = false;
            _instructionTracePending = false;
            FlushPrefetch();
            _skipRetirePrefetchTopUp = true;
        }

        private static ushort CreateBusErrorStatusWord(
            ushort instructionWord,
            ushort savedStatusRegister,
            bool isWrite,
            M68kBusAccessKind accessKind)
        {
            var instruction = accessKind == M68kBusAccessKind.CpuInstructionFetch;
            var supervisor = (savedStatusRegister & M68kCpuState.Supervisor) != 0;
            var status = instruction ? 0x02 : 0x01;
            if (supervisor)
            {
                status |= 0x04;
            }

            if (!isWrite)
            {
                status |= 0x10;
            }

            return (ushort)((instructionWord & 0xFFE0) | status);
        }

        private static uint AddressIncrement(int reg, M68kOperandSize size)
            => M68kIntegerSemantics.AddressIncrement(reg, size);

        private static int EstimateEaCycles(EaOperand source, EaOperand destination, M68kOperandSize size, bool write)
        {
            _ = source;
            _ = destination;
            _ = write;
            var baseCycles = size == M68kOperandSize.Long ? 12 : 8;
            if (destination.IsRegister)
            {
                baseCycles = Math.Max(baseCycles, 4 + source.EaCycles);
            }

            return baseCycles;
        }

        private static int GetMultiplyCoreCycles(uint sourceValue, bool signed)
            => M68kIntegerSemantics.GetMultiplyCoreCycles(sourceValue, signed);

        private static int GetDivideCoreCycles(uint dividend, ushort divisor, bool signed)
            => M68kIntegerSemantics.GetDivideCoreCycles(dividend, divisor, signed);

        private static int CountBits(int value)
            => M68kIntegerSemantics.CountBits((uint)value);

        private readonly struct PlannedEaOperand
        {
            private PlannedEaOperand(
                int kind,
                int register,
                uint address,
                uint immediate,
                M68kOperandSize size,
                int eaCycles,
                uint addressErrorStackedProgramCounter,
                int postIncrementRegister,
                uint postIncrement,
                bool completePostIncrementOnRead,
                M68kBusAccessKind readFaultAccessKind,
                bool descendingLongWrite,
                bool completePostIncrementBeforeRead,
                int delayedPredecrementRegister,
                uint delayedPredecrementValue)
            {
                Kind = kind;
                Register = register;
                Address = address;
                Immediate = immediate;
                Size = size;
                EaCycles = eaCycles;
                AddressErrorStackedProgramCounter = addressErrorStackedProgramCounter;
                PostIncrementRegister = postIncrementRegister;
                PostIncrement = postIncrement;
                CompletePostIncrementOnRead = completePostIncrementOnRead;
                ReadFaultAccessKind = readFaultAccessKind;
                DescendingLongWrite = descendingLongWrite;
                CompletePostIncrementBeforeRead = completePostIncrementBeforeRead;
                DelayedPredecrementRegister = delayedPredecrementRegister;
                DelayedPredecrementValue = delayedPredecrementValue;
            }

            public int Kind { get; }

            public int Register { get; }

            public uint Address { get; }

            public uint Immediate { get; }

            public M68kOperandSize Size { get; }

            public int EaCycles { get; }

            public uint AddressErrorStackedProgramCounter { get; }

            public int PostIncrementRegister { get; }

            public uint PostIncrement { get; }

            public bool CompletePostIncrementOnRead { get; }

            public M68kBusAccessKind ReadFaultAccessKind { get; }

            public bool DescendingLongWrite { get; }

            public bool CompletePostIncrementBeforeRead { get; }

            public int DelayedPredecrementRegister { get; }

            public uint DelayedPredecrementValue { get; }

            public bool IsRegister => Kind is 0 or 1;

            public static PlannedEaOperand DataRegister(int register, M68kOperandSize size)
                => new PlannedEaOperand(
                    0,
                    register,
                    0,
                    0,
                    size,
                    0,
                    0,
                    -1,
                    0,
                    completePostIncrementOnRead: true,
                    M68kBusAccessKind.CpuDataRead,
                    descendingLongWrite: false,
                    completePostIncrementBeforeRead: false,
                    delayedPredecrementRegister: -1,
                    delayedPredecrementValue: 0);

            public static PlannedEaOperand AddressRegister(int register, M68kOperandSize size)
                => new PlannedEaOperand(
                    1,
                    register,
                    0,
                    0,
                    size,
                    0,
                    0,
                    -1,
                    0,
                    completePostIncrementOnRead: true,
                    M68kBusAccessKind.CpuDataRead,
                    descendingLongWrite: false,
                    completePostIncrementBeforeRead: false,
                    delayedPredecrementRegister: -1,
                    delayedPredecrementValue: 0);

            public static PlannedEaOperand Memory(
                uint address,
                M68kOperandSize size,
                int eaCycles,
                uint addressErrorStackedProgramCounter,
                int postIncrementRegister = -1,
                uint postIncrement = 0,
                bool completePostIncrementOnRead = true,
                M68kBusAccessKind readFaultAccessKind = M68kBusAccessKind.CpuDataRead,
                bool descendingLongWrite = false,
                bool completePostIncrementBeforeRead = false,
                int delayedPredecrementRegister = -1,
                uint delayedPredecrementValue = 0)
                => new PlannedEaOperand(
                    2,
                    0,
                    address,
                    0,
                    size,
                    eaCycles,
                    addressErrorStackedProgramCounter,
                    postIncrementRegister,
                    postIncrement,
                    completePostIncrementOnRead,
                    readFaultAccessKind,
                    descendingLongWrite,
                    completePostIncrementBeforeRead,
                    delayedPredecrementRegister,
                    delayedPredecrementValue);

            public static PlannedEaOperand ImmediateValue(uint value, M68kOperandSize size)
                => new PlannedEaOperand(
                    3,
                    0,
                    0,
                    value,
                    size,
                    size == M68kOperandSize.Long ? 8 : 4,
                    0,
                    -1,
                    0,
                    completePostIncrementOnRead: true,
                    M68kBusAccessKind.CpuDataRead,
                    descendingLongWrite: false,
                    completePostIncrementBeforeRead: false,
                    delayedPredecrementRegister: -1,
                    delayedPredecrementValue: 0);
        }

        private readonly struct EaOperand
        {
            private readonly M68kInterpreterCore<TBus, TCpuDataAccess> _cpu;
            private readonly int _kind;
            private readonly int _reg;
            private readonly uint _immediate;
            private readonly uint _addressErrorStackedProgramCounter;
            private readonly int _postIncrementRegister;
            private readonly uint _postIncrement;
            private readonly bool _completePostIncrementOnRead;
            private readonly M68kBusAccessKind _readFaultAccessKind;
            private readonly bool _descendingLongWrite;
            private readonly bool _completePostIncrementBeforeRead;
            private readonly int _delayedPredecrementRegister;
            private readonly uint _delayedPredecrementValue;

            private EaOperand(
                M68kInterpreterCore<TBus, TCpuDataAccess> cpu,
                int kind,
                int reg,
                uint address,
                uint immediate,
                M68kOperandSize size,
                int eaCycles,
                uint addressErrorStackedProgramCounter,
                int postIncrementRegister,
                uint postIncrement,
                bool completePostIncrementOnRead,
                M68kBusAccessKind readFaultAccessKind,
                bool descendingLongWrite,
                bool completePostIncrementBeforeRead,
                int delayedPredecrementRegister,
                uint delayedPredecrementValue)
            {
                _cpu = cpu;
                _kind = kind;
                _reg = reg;
                Address = address;
                _immediate = immediate;
                _addressErrorStackedProgramCounter = addressErrorStackedProgramCounter;
                _postIncrementRegister = postIncrementRegister;
                _postIncrement = postIncrement;
                _completePostIncrementOnRead = completePostIncrementOnRead;
                _readFaultAccessKind = readFaultAccessKind;
                _descendingLongWrite = descendingLongWrite;
                _completePostIncrementBeforeRead = completePostIncrementBeforeRead;
                _delayedPredecrementRegister = delayedPredecrementRegister;
                _delayedPredecrementValue = delayedPredecrementValue;
                Size = size;
                EaCycles = eaCycles;
            }

            public uint Address { get; }

            public uint AddressErrorStackedProgramCounter => _addressErrorStackedProgramCounter;

            public M68kBusAccessKind ReadFaultAccessKind => _readFaultAccessKind;

            public M68kOperandSize Size { get; }

            public int EaCycles { get; }

            public bool IsRegister => _kind is 0 or 1;

            public static EaOperand DataRegister(M68kInterpreterCore<TBus, TCpuDataAccess> cpu, int reg, M68kOperandSize size)
            {
                return new EaOperand(
                    cpu,
                    0,
                    reg,
                    0,
                    0,
                    size,
                    eaCycles: 0,
                    addressErrorStackedProgramCounter: 0,
                    postIncrementRegister: -1,
                    postIncrement: 0,
                    completePostIncrementOnRead: true,
                    readFaultAccessKind: M68kBusAccessKind.CpuDataRead,
                    descendingLongWrite: false,
                    completePostIncrementBeforeRead: false,
                    delayedPredecrementRegister: -1,
                    delayedPredecrementValue: 0);
            }

            public static EaOperand AddressRegister(M68kInterpreterCore<TBus, TCpuDataAccess> cpu, int reg, M68kOperandSize size)
            {
                return new EaOperand(
                    cpu,
                    1,
                    reg,
                    0,
                    0,
                    size,
                    eaCycles: 0,
                    addressErrorStackedProgramCounter: 0,
                    postIncrementRegister: -1,
                    postIncrement: 0,
                    completePostIncrementOnRead: true,
                    readFaultAccessKind: M68kBusAccessKind.CpuDataRead,
                    descendingLongWrite: false,
                    completePostIncrementBeforeRead: false,
                    delayedPredecrementRegister: -1,
                    delayedPredecrementValue: 0);
            }

            public static EaOperand Memory(
                M68kInterpreterCore<TBus, TCpuDataAccess> cpu,
                uint address,
                M68kOperandSize size,
                int eaCycles,
                uint addressErrorStackedProgramCounter,
                int postIncrementRegister = -1,
                uint postIncrement = 0,
                bool completePostIncrementOnRead = true,
                M68kBusAccessKind readFaultAccessKind = M68kBusAccessKind.CpuDataRead,
                bool descendingLongWrite = false,
                bool completePostIncrementBeforeRead = false,
                int delayedPredecrementRegister = -1,
                uint delayedPredecrementValue = 0)
            {
                return new EaOperand(
                    cpu,
                    2,
                    0,
                    address,
                    0,
                    size,
                    eaCycles,
                    addressErrorStackedProgramCounter,
                    postIncrementRegister,
                    postIncrement,
                    completePostIncrementOnRead,
                    readFaultAccessKind,
                    descendingLongWrite,
                    completePostIncrementBeforeRead,
                    delayedPredecrementRegister,
                    delayedPredecrementValue);
            }

            public static EaOperand Immediate(M68kInterpreterCore<TBus, TCpuDataAccess> cpu, uint value, M68kOperandSize size)
            {
                return new EaOperand(
                    cpu,
                    3,
                    0,
                    0,
                    value,
                    size,
                    eaCycles: size == M68kOperandSize.Long ? 8 : 4,
                    addressErrorStackedProgramCounter: 0,
                    postIncrementRegister: -1,
                    postIncrement: 0,
                    completePostIncrementOnRead: true,
                    readFaultAccessKind: M68kBusAccessKind.CpuDataRead,
                    descendingLongWrite: false,
                    completePostIncrementBeforeRead: false,
                    delayedPredecrementRegister: -1,
                    delayedPredecrementValue: 0);
            }

            public uint Read(bool splitLongword = false)
            {
                return _kind switch
                {
                    0 => _cpu.State.D[_reg] & M68kCpuState.Mask(Size),
                    1 => Size == M68kOperandSize.Word ? _cpu.State.A[_reg] & 0xFFFF : _cpu.State.A[_reg],
                    2 => Size switch
                    {
                        M68kOperandSize.Byte => ReadByte(),
                        M68kOperandSize.Word => ReadWord(),
                        _ => ReadLong(splitLongword)
                    },
                    3 => _immediate & M68kCpuState.Mask(Size),
                    _ => 0
                };
            }

            public byte ReadByte(bool sampleIplOnReadWait = false)
            {
                _cpu._dataAccessStackedProgramCounter = _addressErrorStackedProgramCounter;
                _cpu._dataReadFaultAccessKind = _readFaultAccessKind;
                if (EaCycles > 0)
                {
                    _cpu.AddInstructionCyclesFromBase(_cpu._instructionCycleFloor, EaCycles);
                }

                CompleteBeforeReadMemoryAccess();
                var value = _cpu.ReadByte(Address, sampleIplOnReadWait);
                CompleteReadMemoryAccess();
                return value;
            }

            private ushort ReadWord()
            {
                _cpu._dataAccessStackedProgramCounter = _addressErrorStackedProgramCounter;
                _cpu._dataReadFaultAccessKind = _readFaultAccessKind;
                if (EaCycles > 0)
                {
                    _cpu.AddInstructionCyclesFromBase(_cpu._instructionCycleFloor, EaCycles);
                }

                CompleteBeforeReadMemoryAccess();
                var value = _cpu.ReadWord(Address);
                CompleteReadMemoryAccess();
                return value;
            }

            private uint ReadLong(bool splitLongword)
            {
                _cpu._dataAccessStackedProgramCounter = _addressErrorStackedProgramCounter;
                _cpu._dataReadFaultAccessKind = _readFaultAccessKind;
                if (EaCycles > 0)
                {
                    _cpu.AddInstructionCyclesFromBase(_cpu._instructionCycleFloor, EaCycles);
                }

                CompleteBeforeReadMemoryAccess();
                var value = _cpu.ReadLong(Address, splitLongword);
                CompleteReadMemoryAccess();
                return value;
            }

            public uint ReadLongWithIplSampleBetweenWords(bool immediateIpl = false)
            {
                _cpu._dataAccessStackedProgramCounter = _addressErrorStackedProgramCounter;
                _cpu._dataReadFaultAccessKind = _readFaultAccessKind;
                if (EaCycles > 0)
                {
                    _cpu.AddInstructionCyclesFromBase(_cpu._instructionCycleFloor, EaCycles);
                }

                CompleteBeforeReadMemoryAccess();
                var value = _cpu.ReadLongWithIplSampleBetweenWords(Address, immediateIpl);
                CompleteReadMemoryAccess();
                return value;
            }

            private void CompleteReadMemoryAccess()
            {
                if (_completePostIncrementOnRead && !_completePostIncrementBeforeRead)
                {
                    CompleteMemoryAccess();
                }
            }

            private void CompleteBeforeReadMemoryAccess()
            {
                if (_completePostIncrementBeforeRead)
                {
                    CompleteMemoryAccess();
                }
            }

            private void CompleteMemoryAccess()
            {
                if (_postIncrementRegister >= 0)
                {
                    _cpu.SetAddressRegister(
                        _postIncrementRegister,
                        _cpu.State.A[_postIncrementRegister] + _postIncrement);
                }
            }

            public void Write(uint value, bool readModifyWrite = false, M68000LongMoveIplSample moveIplSample = M68000LongMoveIplSample.None)
            {
                value &= M68kCpuState.Mask(Size);
                switch (_kind)
                {
                    case 0:
                        _cpu.WriteDataRegister(_reg, value, Size);
                        break;
                    case 1:
                        _cpu.SetAddressRegister(
                            _reg,
                            Size == M68kOperandSize.Word
                                ? M68kCpuState.SignExtend(value, M68kOperandSize.Word)
                                : value);
                        break;
                    case 2:
                        _cpu._dataAccessStackedProgramCounter = _addressErrorStackedProgramCounter;
                        if (EaCycles > 0)
                        {
                            _cpu.AddInstructionCycles(EaCycles);
                        }

                        if (Size == M68kOperandSize.Byte)
                        {
                            _cpu.WriteByte(Address, (byte)value);
                        }
                        else if (Size == M68kOperandSize.Word)
                        {
                            _cpu.WriteWord(Address, (ushort)value);
                        }
                        else if (readModifyWrite ? !_cpu._useM68020BriefIndexedAddressing : _descendingLongWrite)
                        {
                            _cpu.WriteLongDescending(Address, value);
                        }
                        else
                        {
                            _cpu.WriteLong(Address, value, moveIplSample);
                        }

                        if (!_completePostIncrementBeforeRead)
                        {
                            CompleteMemoryAccess();
                        }

                        if (_delayedPredecrementRegister >= 0)
                        {
                            _cpu.SetAddressRegister(_delayedPredecrementRegister, _delayedPredecrementValue);
                        }

                        break;
                    default:
                        throw new M68kEmulationException("Cannot write to an immediate MC68000 operand.");
                }
            }
        }
    }

    internal sealed class M68kInterpreter : M68kInterpreterCore<IM68kBus, M68kNoExactCpuDataAccess<IM68kBus>>
    {
        public M68kInterpreter(
            IM68kBus bus,
            M68kOpcodePlanDispatch opcodePlanDispatch = M68kOpcodePlanDispatch.KindTable)
            : base(bus, default, opcodePlanDispatch)
        {
        }

        internal M68kInterpreter(
            IM68kBus bus,
            M68kCpuState state,
            M68kInstructionFrequencyMatrix? instructionFrequency = null,
            bool enableInstructionFetchWindow = true,
            bool enableCpuBusPhaseTrace = true,
            bool enableOpcodePlan = true,
            M68kOpcodePlanDispatch opcodePlanDispatch = M68kOpcodePlanDispatch.KindTable,
            bool useM68020BriefIndexedAddressing = false)
            : base(
                bus,
                default,
                state,
                instructionFrequency,
                enableInstructionFetchWindow,
                enableCpuBusPhaseTrace,
                enableOpcodePlan,
                opcodePlanDispatch,
                useM68020BriefIndexedAddressing)
        {
        }

    }
}
