/*
 * Copyright (C) 2026 Ilkka Lehtoranta
 * SPDX-License-Identifier: MIT
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace CopperMod.Amiga.Bus
{
    internal readonly record struct AgaUnsupportedFeatureTrace(
        long Cycle,
        int BeamLine,
        int BeamHorizontal,
        uint ProgramCounter,
        ushort Register,
        ushort Value,
        string Feature);

    internal readonly struct HostGatewayStub
    {
        public HostGatewayStub(uint address, uint token, Func<M68kCpuState, M68kHostGatewayResult> callback)
        {
            Address = address;
            Token = token;
            Callback = callback ?? throw new ArgumentNullException(nameof(callback));
        }

        public uint Address { get; }

        public uint Token { get; }

        public Func<M68kCpuState, M68kHostGatewayResult> Callback { get; }
    }

    /// <summary>Owns a reversible six-byte ROM gateway overlay.</summary>
    public sealed class HostGatewayOverlay : IDisposable
    {
        private readonly AmigaBus _bus;
        private readonly uint _address;
        private readonly uint _token;
        private bool _disposed;

        internal HostGatewayOverlay(AmigaBus bus, uint address, uint token, byte[] originalBytes)
        {
            _bus = bus;
            _address = address;
            _token = token;
            OriginalBytes = originalBytes;
        }

        /// <summary>Six ROM bytes present before this overlay was installed.</summary>
        public ReadOnlyMemory<byte> OriginalBytes { get; }

        /// <summary>Removes the virtual gateway and exposes the original bytes again.</summary>
        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                _bus.RemoveHostGateway(_address, _token);
            }
        }
    }

    /// <summary>
    /// Owns a reversible interceptor over an existing host gateway. The prior
    /// token and callback are restored exactly when the scope is disposed.
    /// Intended for deterministic host-boundary fault instrumentation.
    /// </summary>
    internal sealed class HostGatewayInterposition : IDisposable
    {
        private readonly AmigaBus _bus;
        private readonly uint _address;
        private readonly uint _token;
        private readonly HostGatewayStub _previous;
        private bool _disposed;

        internal HostGatewayInterposition(
            AmigaBus bus,
            uint address,
            uint token,
            HostGatewayStub previous)
        {
            _bus = bus;
            _address = address;
            _token = token;
            _previous = previous;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _bus.RestoreHostGatewayInterposition(
                _address,
                _token,
                _previous);
        }
    }

    internal sealed partial class Bus :
        IM68kBus,
        IM68kCodeReader,
        IM68kStablePhysicalAddressMap,
        IM68kFastMemoryBus,
        IM68kCpuBusPhaseTrace,
        IM68kInstructionRetirementTrace,
        IM68000BusCycleTiming,
        IM68kInstructionFetchWindowBus,
        IM68kFixedPlanRunBus,
        IM68kDeferredCpuInstructionTiming,
        IM68kJitBus,
        IM68kJitFastMemoryBus,
        IM68kJitTimedMemoryBus,
        IM68kJitDirectRamBus
    {
        // Private emulator instruction: FF00 followed by a big-endian 32-bit host token.
        private const ushort HostGatewayOpcode = 0xFF00;
        private const int HostGatewayInstructionLength = 6;
        private const int MaxCapturedBusAccesses = 65536;
        private const int MaxCapturedCpuBusPhases = 65536;
        private const int MaxCapturedCustomRegisterReads = 65536;
        private const int MaxCapturedCustomRegisterWrites = 65536;
        private const int MaxAgaUnsupportedFeatureTraceEntries = 4096;
        private const ulong FixedDisplayWordHashOffset = 14695981039346656037UL;
        private const ulong FixedDisplayWordHashPrime = 1099511628211UL;
        private const int MaxPendingInterruptEvents = 65536;
        private const int InstructionFetchWindowMaxBytes = 256;
        private const uint CpuAddressMask = 0x00FF_FFFFu;
        private const int CpuBusBankShift = 16;
        private const int CpuBusBankSize = 1 << CpuBusBankShift;
        private const int CpuBusBankCount = 1 << (24 - CpuBusBankShift);
        private const int JitDirectRamBankCount = 1 << (32 - CpuBusBankShift);
        private const uint CustomRegisterBaseAddress = 0x00DFF000;
        private const int MaxDeferredCpuDataAccesses = 64;
        private const long DeferredCpuBusBatchDefaultCycleWindow = 4096;
        private const int CodeGenerationPageShift = 8;
        private const int HostTrapStubPageCount = 1 << (24 - CodeGenerationPageShift);
        private const string ExactCpuChipSlotFastPathSwitch = "CopperMod.Amiga.ExactCpuChipSlotFastPath";
        private const string ExactCpuChipSlotFastPathEnvironmentVariable = "COPPER_AMIGA_EXACT_CPU_CHIP_SLOT_FAST";
        private const bool ExactCpuChipSlotFastPathDefault = true;
        private const string PaulaDmaFixedSlotFastPathSwitch = "CopperMod.Amiga.PaulaDmaFixedSlotFastPath";
        private const string PaulaDmaFixedSlotFastPathEnvironmentVariable = "COPPER_AMIGA_PAULA_DMA_FIXED_SLOT_FAST";
        private const bool PaulaDmaFixedSlotFastPathDefault = false;
        private const byte CiaAPortAResetLatch = 0xFC;
        private const byte CiaAPortAResetDataDirection = 0x03;
        private const byte CiaAPortAOverlayBit = 0x01;
        private const byte CiaAPortAAudioFilterBit = 0x02;

        private interface IBusWritePolicy
        {
            AmigaBusRequester Requester { get; }
        }

        private readonly struct CpuWritePolicy : IBusWritePolicy
        {
            public AmigaBusRequester Requester
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => AmigaBusRequester.Cpu;
            }
        }

        private readonly struct HostWritePolicy : IBusWritePolicy
        {
            public AmigaBusRequester Requester
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => AmigaBusRequester.Host;
            }
        }

        private readonly struct RequesterWritePolicy : IBusWritePolicy
        {
            private readonly AmigaBusRequester _requester;

            public RequesterWritePolicy(AmigaBusRequester requester)
            {
                _requester = requester;
            }

            public AmigaBusRequester Requester
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => _requester;
            }
        }

        private interface ICpuWriteTarget
        {
            void WriteByte(AmigaBus bus, uint address, byte value, long grantedCycle);

            void WriteWord(AmigaBus bus, uint address, ushort value, long grantedCycle);

            void WriteLong(AmigaBus bus, uint address, uint value, long firstWordCycle, long secondWordCycle);
        }

        private readonly struct CustomRegisterCpuWriteTarget : ICpuWriteTarget
        {
            public void WriteByte(AmigaBus bus, uint address, byte value, long grantedCycle)
                => bus.WriteCpuCustomRegisterByte(address, value, grantedCycle);

            public void WriteWord(AmigaBus bus, uint address, ushort value, long grantedCycle)
                => bus.WriteCpuCustomRegisterWord(address, value, grantedCycle);

            public void WriteLong(AmigaBus bus, uint address, uint value, long firstWordCycle, long secondWordCycle)
                => bus.WriteCpuCustomRegisterLong(address, value, firstWordCycle, secondWordCycle);
        }

        private readonly struct ChipRamCpuWriteTarget : ICpuWriteTarget
        {
            public void WriteByte(AmigaBus bus, uint address, byte value, long grantedCycle)
                => bus.WriteCpuChipRamByte(address, value, grantedCycle);

            public void WriteWord(AmigaBus bus, uint address, ushort value, long grantedCycle)
                => bus.WriteCpuChipRamWord(address, value, grantedCycle);

            public void WriteLong(AmigaBus bus, uint address, uint value, long firstWordCycle, long secondWordCycle)
                => bus.WriteCpuChipRamLong(address, value, firstWordCycle, secondWordCycle);
        }

        private readonly struct ExpansionRamCpuWriteTarget : ICpuWriteTarget
        {
            public void WriteByte(AmigaBus bus, uint address, byte value, long grantedCycle)
                => bus.WriteCpuExpansionRamByte(address, value, grantedCycle);

            public void WriteWord(AmigaBus bus, uint address, ushort value, long grantedCycle)
                => bus.WriteCpuExpansionRamWord(address, value, grantedCycle);

            public void WriteLong(AmigaBus bus, uint address, uint value, long firstWordCycle, long secondWordCycle)
                => bus.WriteCpuExpansionRamLong(address, value, firstWordCycle, secondWordCycle);
        }

        private readonly struct RealFastRamCpuWriteTarget : ICpuWriteTarget
        {
            public void WriteByte(AmigaBus bus, uint address, byte value, long grantedCycle)
                => bus.WriteCpuRealFastRamByte(address, value, grantedCycle);

            public void WriteWord(AmigaBus bus, uint address, ushort value, long grantedCycle)
                => bus.WriteCpuRealFastRamWord(address, value, grantedCycle);

            public void WriteLong(AmigaBus bus, uint address, uint value, long firstWordCycle, long secondWordCycle)
                => bus.WriteCpuRealFastRamLong(address, value, firstWordCycle, secondWordCycle);
        }

        private readonly struct RtgVramCpuWriteTarget : ICpuWriteTarget
        {
            public void WriteByte(AmigaBus bus, uint address, byte value, long grantedCycle)
                => bus.WriteCpuRtgVramByte(address, value, grantedCycle);

            public void WriteWord(AmigaBus bus, uint address, ushort value, long grantedCycle)
                => bus.WriteCpuRtgVramWord(address, value, grantedCycle);

            public void WriteLong(AmigaBus bus, uint address, uint value, long firstWordCycle, long secondWordCycle)
                => bus.WriteCpuRtgVramLong(address, value, firstWordCycle, secondWordCycle);
        }

        private readonly struct CiaCpuWriteTarget : ICpuWriteTarget
        {
            public void WriteByte(AmigaBus bus, uint address, byte value, long grantedCycle)
                => bus.WriteCpuCiaByte(address, value, grantedCycle);

            public void WriteWord(AmigaBus bus, uint address, ushort value, long grantedCycle)
                => bus.WriteRawWord(address, value, grantedCycle, default(CpuWritePolicy));

            public void WriteLong(AmigaBus bus, uint address, uint value, long firstWordCycle, long secondWordCycle)
                => bus.WriteRawLong(address, value, firstWordCycle, secondWordCycle, default(CpuWritePolicy));
        }

        private readonly struct FallbackCpuWriteTarget : ICpuWriteTarget
        {
            public void WriteByte(AmigaBus bus, uint address, byte value, long grantedCycle)
                => bus.WriteRawByte(address, value, grantedCycle, default(CpuWritePolicy));

            public void WriteWord(AmigaBus bus, uint address, ushort value, long grantedCycle)
                => bus.WriteRawWord(address, value, grantedCycle, default(CpuWritePolicy));

            public void WriteLong(AmigaBus bus, uint address, uint value, long firstWordCycle, long secondWordCycle)
                => bus.WriteRawLong(address, value, firstWordCycle, secondWordCycle, default(CpuWritePolicy));
        }

        private readonly AmigaChipRamBackend _chipRam;
        private readonly byte[] _chipRamData;
        private readonly int _chipRamMask;
        private readonly AmigaLinearRamBackend _expansionRam;
        private readonly AmigaLinearRamBackend _realFastRam;
        private readonly AutoconfigFastRamBoard? _autoconfigFastRam;
        private readonly RtgVramBackend _rtgVram;
        private readonly AutoconfigRtgBoard? _autoconfigRtg;
        private readonly AutoconfigChain _autoconfig;
        private readonly Dictionary<uint, HostGatewayStub> _hostTrapStubs = new Dictionary<uint, HostGatewayStub>();
        private readonly Dictionary<uint, Func<M68kCpuState, M68kHostGatewayResult>> _relocatableHostTrapStubs = new Dictionary<uint, Func<M68kCpuState, M68kHostGatewayResult>>();
        private readonly List<uint> _hostTrapStubAddresses = new List<uint>();
        private readonly bool[] _hostTrapStubPages = new bool[HostTrapStubPageCount];
        private readonly AmigaMappedMemoryBackend _mappedMemory = new AmigaMappedMemoryBackend();
        private readonly List<AmigaCiaInterruptEvent> _pendingCiaInterrupts = new List<AmigaCiaInterruptEvent>(16);
        private readonly AmigaCiaInterruptEvent[] _drainedCiaInterruptBuffer = new AmigaCiaInterruptEvent[MaxPendingInterruptEvents];
        private readonly ReusableReadOnlyList<AmigaCiaInterruptEvent> _drainedCiaInterrupts = new ReusableReadOnlyList<AmigaCiaInterruptEvent>();
        private readonly uint[] _instructionFetchWindowGeneration = { 1u };
        private readonly BoundedBusAccessLog _busAccesses = new BoundedBusAccessLog(MaxCapturedBusAccesses);
        private readonly BoundedCpuBusPhaseLog _cpuBusPhases = new BoundedCpuBusPhaseLog(MaxCapturedCpuBusPhases);
        private Action<M68kInstructionRetirementTrace>? _cpuInstructionRetirementObserver;
        private Action<AmigaCpuBusPhaseTrace>? _cpuBusPhaseObserver;
        private readonly BoundedReadLog _customRegisterReads = new BoundedReadLog(MaxCapturedCustomRegisterReads);
        private readonly BoundedWriteLog _customRegisterWrites = new BoundedWriteLog(MaxCapturedCustomRegisterWrites);
        private readonly List<AgaUnsupportedFeatureTrace> _agaUnsupportedFeatureTrace = new(MaxAgaUnsupportedFeatureTraceEntries);
        private Func<uint>? _agaTraceProgramCounterProvider;
        private ulong _capturedFixedDisplayWordHash = FixedDisplayWordHashOffset;
        private int _capturedFixedDisplayWordCount;
        private readonly CustomRegisterFile _customRegisterFile;
        private BoundedCpuChipRamWriteTraceLog? _cpuChipRamWriteTrace;
        private BoundedReadLog? _customRegisterReadTrace;
        private uint _cpuChipRamWriteTraceStart;
        private uint _cpuChipRamWriteTraceEndExclusive;
        private ushort _customRegisterReadTraceStart;
        private ushort _customRegisterReadTraceEndExclusive;
        private readonly IAgnusChipSlotTiming _diagnosticChipSlots;
        private readonly AgnusHrmSlotEngine _hrmSlotEngine;
        private readonly AgnusBusExecutor _agnusBusExecutor;
        private readonly AgnusLiveFixedDisplaySlotKernel? _agnusLiveFixedDisplaySlotKernel;
        private readonly AgnusLiveCopperSlotKernel? _agnusLiveCopperSlotKernel;
        private readonly AgnusLiveBlitterSlotKernel? _agnusLiveBlitterSlotKernel;
        private readonly AgnusLivePaulaSlotKernel? _agnusLivePaulaSlotKernel;
        private readonly AgnusLiveDiskSlotKernel? _agnusLiveDiskSlotKernel;
        private readonly AgnusLiveSlotKernel? _agnusLiveSlotKernel;
        private readonly AmigaRasterlineScheduleCache _rasterlineScheduleCache;
        private readonly AmigaHardwareScheduler _hardwareScheduler;
        private readonly CpuBusBankKind[] _cpuBusBankKinds = new CpuBusBankKind[CpuBusBankCount];
        private readonly int[] _cpuBusBankOffsets = new int[CpuBusBankCount];
        private readonly byte[] _jitDirectRamBankKinds = new byte[JitDirectRamBankCount];
        private readonly int[] _jitDirectRamBankOffsets = new int[JitDirectRamBankCount];
        private readonly bool _captureBusAccesses;
        private readonly bool _useFastZeroWaitAccesses;
        private readonly bool _useChipSlotScheduler;
        private readonly bool _useExactCpuChipSlotFastPath;
        /// <summary>
        /// Combined fast-path guard: true when _useExactCpuChipSlotFastPath AND
        /// _useFastZeroWaitAccesses AND !_captureBusAccesses. Eliminates 3 branches
        /// from the per-access hot path.
        /// </summary>
        private readonly bool _exactCpuChipSlotFastPathEnabled;
        private readonly bool _usePaulaDmaFixedSlotFastPath;
        private readonly bool _deferredCpuBusBatchEnabled;
        private readonly bool _deferredCpuInternalNoBusWindowEnabled;
        private readonly bool _forceCpuWaitSlotReference;
        private readonly bool _liveAgnusDmaDefault;
        private readonly bool _hardwareSpecializationEnabled;
        private readonly AmigaRealTimeClock? _realTimeClock;
        private readonly A1200PlatformIo? _a1200PlatformIo;
        private readonly GamePortState[] _gamePorts = { new GamePortState(), new GamePortState() };
        private readonly RasterTiming _rasterTiming;
        private readonly AgnusBeamClock _beamClock;
        private readonly ChipDmaAddressing _chipDmaAddressing;
        private readonly AgnusRegisterBank _agnusRegisters;
        private long _lineCycles;
        private int _customRegisterWriteContextDepth;
        private AmigaBusRequester _customRegisterWriteRequester;
        private ushort _customRegisterWriteOffset;
        private long _customRegisterWriteCycle;
        private HardwareScheduleImpact _customRegisterWriteImpact;
        private bool _romOverlayEnabled = true;

        private long _nextVerticalBlankCycle;
        private long _nextHorizontalSyncIndex;
        private long _nextHorizontalSyncCycle;
        private long _lastRasterAdvanceCycle;
        private long _externalResetCount;
        private bool _externalResyncEnabled;
        private int _externalResyncLine;
        private bool _externalResyncLongFrame;
        private long _externalResyncLineStartCycle;
        private bool _deferredCpuInstructionTimingActive;
        private int _deferredCpuDataAccessCount;
        private readonly long[] _deferredCpuDataRequestedCycles = new long[MaxDeferredCpuDataAccesses];
        private readonly long[] _deferredCpuDataRequestedRetireDelays = new long[MaxDeferredCpuDataAccesses];
        private readonly ulong[] _deferredCpuDataTimingTokens = new ulong[MaxDeferredCpuDataAccesses];
        // Reserved journal metadata for the next routing stage. It remains
        // dormant until the CPU/publication checkpoint parity is exact.
        private readonly uint[] _deferredCpuDataChipFetchAddresses = new uint[MaxDeferredCpuDataAccesses];
        private readonly long[] _deferredCpuDataChipFetchRequestedCycles = new long[MaxDeferredCpuDataAccesses];
        private readonly long[] _deferredCpuDataChipFetchProvenGrantedCycles = new long[MaxDeferredCpuDataAccesses];
        private readonly ushort[] _deferredCpuDataChipFetchSpeculativeValues = new ushort[MaxDeferredCpuDataAccesses];
        private readonly M68kInstructionFetchPublicationPhase[] _deferredCpuDataInstructionFetchPublicationPhases =
            new M68kInstructionFetchPublicationPhase[MaxDeferredCpuDataAccesses];
        private readonly long[] _deferredCpuDataInstructionFetchRetirementFloors =
            new long[MaxDeferredCpuDataAccesses];
        private readonly M68kInstructionFetchPublicationContext[]
            _deferredCpuDataInstructionFetchPublicationContexts =
                new M68kInstructionFetchPublicationContext[MaxDeferredCpuDataAccesses];
        private ulong _deferredCpuDataTimingTokenClock;
        private ulong _lastDeferredCpuInstructionFetchTimingToken;
        private bool _committedBranchInterruptTailPending;
        private long _committedBranchInterruptRequestedCycle;
        private M68kInstructionFetchPublicationContext
            _committedBranchInterruptPublicationContext;
        private long _deferredCpuProjectedRetireDelay;
        private long _deferredCpuProjectedMaxRetireDelay;
        private long _deferredCpuProjectedMaxRetireVirtualCycle;
        private long _deferredCpuProjectedMaxRetireDependencyCompletedCycle;
        private ulong _deferredCpuProjectedMaxRetireDependencyToken;
        private int _deferredCpuProjectedMaxRetireJournalCount;
        private long _deferredCpuProjectedLastVirtualCycle;
        private long _deferredCpuProjectedLastDependencyCompletedCycle;
        private ulong _deferredCpuProjectedLastDependencyToken;
        private int _deferredCpuProjectedLastJournalCount;
        private int _deferredCpuProjectedLastEntryCount;
        private int _deferredCpuProjectedLastRejectReason;
        private int _deferredCpuProjectedLastCpuEventCount;
        private int _deferredCpuProjectedLastFailedIndex;
        private long _deferredCpuProjectedLastFailedRequestedCycle;
        private int _deferredCpuProjectedLastUnsupported;
        private int _deferredCpuProjectedEntryCount;
        private long _deferredCpuProjectedCompletedCycle = -1;
        private long _deferredCpuInstructionPublicationPhaseSlip;
        private readonly long[] _deferredCpuProjectedEntryCompletedCycles =
            new long[MaxDeferredCpuDataAccesses];
        private readonly long[] _deferredCpuProjectedEntryGrantCycles =
            new long[MaxDeferredCpuDataAccesses];
        private M68kDeferredCpuBusCheckpoint _lastDeferredCpuBusCheckpoint;
        private M68kDeferredCpuBusCheckpoint _previousDeferredCpuBusCheckpoint;
        private bool _deferredCpuTrimmedPendingTransitionActive;
        private long _deferredCpuTrimmedPendingOriginalCycle;
        private long _deferredCpuInstructionPublicationPhaseSlipGroup;
        private ulong _deferredCpuInstructionPublicationPhaseSlipToken;
        private long _deferredCpuInstructionPublicationPhaseSlipVirtualReadyCycle;
        private long _deferredCpuInstructionPublicationPhaseSlipActualReadyCycle;
        private M68kInstructionFetchPublicationContext
            _deferredCpuInstructionPublicationPhaseSlipContext;
        private M68kInstructionFetchPublicationContext
            _deferredCpuInstructionFetchLastCapturedPublicationContext;
        private ulong _deferredCpuIrcPairLastToken;
        private long _deferredCpuIrcPairLastReadyCycle = -1;
        private ulong _deferredCpuDataLongShapeBits;
        private ulong _deferredCpuDataCiaShapeBits;
        private ulong _deferredCpuDataInstructionFetchShapeBits;
        private ulong _deferredCpuDataChipFetchShapeBits;
        private CpuChipFetchLease _deferredCpuChipFetchLease;
        private bool _deferredCpuChipFetchLeaseActive;
        private bool _deferredCpuChipFetchEpochArmed;
        private ulong _deferredCpuDataRomShapeBits;
        private long _deferredCpuDataReplayCycle;
        private bool _deferredCpuBusBatchActive;
        private bool _deferredCpuBusBatchRebasesCpuTimeline;
        private bool _deferredCpuBusBatchHasTargetCycle;
        private long _deferredCpuBusBatchTargetCycle;
        private uint _deferredCpuBusBatchEntryProgramCounter;
        private readonly bool _deferredCpuChipWriteJournalEnabled;
        private readonly bool _deferredCpuChipReadSegmentsEnabled;
        private readonly bool _deferredCpuChipInstructionFetchBatchEnabled;
        private readonly bool _deferredCpuChipInstructionFetchShadowEnabled;
        private readonly bool _deferredCpuCustomPointerWritesEnabled;
        private readonly bool _deferredCpuCustomCompositionWritesEnabled;
        private readonly AgnusBusArbitrationMode _agnusBusArbitration;
        private readonly bool _agnusLiveDisplayLedgerEnabled;
        private readonly bool _agnusLiveCopperEnabled;
        private readonly bool _agnusLiveBlitterEnabled;
        private readonly bool _agnusLivePaulaEnabled;
        private readonly bool _agnusLiveDiskEnabled;
        private bool _endingDeferredCpuBusBatch;
        private bool _deferredCpuBusBatchExecutionStarted;
        private M68kTraceBatchWakeSource _deferredCpuBusBatchPendingWakeSource;
        private AmigaDiskController.SchedulerWakeReason _deferredCpuBusBatchPendingDiskWakeReason;
        private long _deferredCpuBusBatchAttempts;
        private long _deferredCpuBusBatchUsed;
        private long _deferredCpuBusBatchInstructions;
        private long _deferredCpuBusBatchSkippedInstructionFlushes;
        private long _deferredCpuBusBatchFlushes;
        private long _deferredCpuTimingProjectionAttempts;
        private long _deferredCpuTimingProjectionSupported;
        private long _deferredCpuTimingProjectionMatches;
        private long _deferredCpuTimingProjectionMismatches;
        private long _deferredCpuChipInstructionFetchShadowAttempts;
        private long _deferredCpuChipInstructionFetchShadowSupported;
        private long _deferredCpuChipInstructionFetchShadowMismatches;
        private long _deferredCpuChipFetchAdmissionAttempts;
        private long _deferredCpuChipFetchAdmissionInactive;
        private long _deferredCpuChipFetchAdmissionEnvironment;
        private long _deferredCpuChipFetchAdmissionMapping;
        private long _deferredCpuChipFetchAdmissionMixedJournal;
        private long _deferredCpuChipFetchAdmissionCapacity;
        private long _deferredCpuChipFetchAdmissionLeaseRejected;
        private long _deferredCpuChipFetchAdmissionProofRejected;
        private long _deferredCpuChipFetchAdmissionAccepted;
        private ulong _deferredCpuChipFetchLastScopedRejectedLeaseId;
        private long _deferredCpuChipFetchFixedPlanFirstRejects;
        private long _deferredCpuChipFetchFixedPlanRejectBatchActive;
        private long _deferredCpuChipFetchFixedPlanRejectExecutionStarted;
        private long _deferredCpuChipFetchFixedPlanRejectJournalEmpty;
        private long _deferredCpuChipFetchFixedPlanRejectJournalNonEmpty;
        private long _deferredCpuChipFetchFixedPlanRejectRebased;
        private string _deferredCpuChipFetchFixedPlanFirstTrace = string.Empty;
        private string _deferredCpuChipInstructionFetchShadowFirstMismatch = string.Empty;
        private string _deferredCpuTimingProjectionFirstMismatch = string.Empty;
        private long _deferredCpuBusBatchExitTargetCycle;
        private long _deferredCpuBusBatchExitMaxInstructions;
        private long _deferredCpuBusBatchExitChipVisibleAccess;
        private long _deferredCpuBusBatchExitPcLeftFastWindow;
        private long _deferredCpuBusBatchExitException;
        private long _deferredCpuBusBatchExitUnsupported;
        private long _deferredCpuBusBatchWakeTargetCycle;
        private long _deferredCpuBusBatchWakePendingInterrupt;
        private long _deferredCpuBusBatchWakeVerticalBlank;
        private long _deferredCpuBusBatchWakeHorizontalSyncTod;
        private long _deferredCpuBusBatchWakeCiaTimer;
        private long _deferredCpuBusBatchWakeDisk;
        private long _deferredCpuBusBatchWakePaula;
        private long _deferredCpuBusBatchWakeCopper;
        private long _deferredCpuBusBatchWakeBlitter;
        private long _deferredCpuBusBatchDiskWakePendingDma;
        private long _deferredCpuBusBatchDiskWakeActiveDmaProgress;
        private long _deferredCpuBusBatchDiskWakeActiveDmaCompletion;
        private long _deferredCpuBusBatchDiskWakeSyncCandidate;
        private long _deferredCpuBusBatchDiskWakeIndexPulse;
        private long _deferredCpuBusBatchDiskWakePassiveByteReady;
        private long _deferredCpuBusBatchDiskWakeUnknown;
        private long _deferredCpuBatchExitChipAccessCycle = -1;
        private long _deferredCpuInternalNoBusWindowAttempts;
        private long _deferredCpuInternalNoBusWindowUsed;
        private long _deferredCpuInternalNoBusWindowTotalCycles;
        private long _deferredCpuInternalNoBusWindowAdvancedCycles;
        private long _deferredCpuInternalNoBusWindowMultiply;
        private long _deferredCpuInternalNoBusWindowDivide;
        private long _deferredCpuInternalNoBusWindowWakeTargetCycle;
        private long _deferredCpuInternalNoBusWindowWakePendingInterrupt;
        private long _deferredCpuInternalNoBusWindowWakeVerticalBlank;
        private long _deferredCpuInternalNoBusWindowWakeHorizontalSyncTod;
        private long _deferredCpuInternalNoBusWindowWakeCiaTimer;
        private long _deferredCpuInternalNoBusWindowWakeDisk;
        private long _deferredCpuInternalNoBusWindowWakePaula;
        private long _deferredCpuInternalNoBusWindowWakeCopper;
        private long _deferredCpuInternalNoBusWindowWakeBlitter;
        private enum CpuBusBankKind : byte
        {
            Unmapped,
            ChipRam,
            ExpansionRam,
            RealFastRam,
            RomOverlay,
            MappedRom,
            Special
        }

        private AmigaBusAccessResult? _lastCpuBusAccess;
        private AgnusChipSlotSnapshot? _lastCpuBusGrantedSlot;
        private ushort _chipDataBusLatch = 0xFFFF;
        private long _chipDataBusLatchCycle = long.MinValue;
        private bool _chipDataBusLatchWasDma;
        private AmigaBusRequester _chipDataBusLatchRequester = AmigaBusRequester.Host;
        private AmigaBusAccessKind _chipDataBusLatchKind = AmigaBusAccessKind.HostTrap;

        internal long ExecutedChipBusHorizon => _chipDataBusLatchCycle;
        private uint _cpuPhysicalAddressMapGeneration = 1;
        private int _hostAcceleratorAccessDepth;
        private uint _hostAcceleratorRealFastWriteStart = uint.MaxValue;
        private uint _hostAcceleratorRealFastWriteEnd;
        private uint _hostAcceleratorRtgWriteStart = uint.MaxValue;
        private uint _hostAcceleratorRtgWriteEnd;
        private byte[]? _hostAcceleratorReadWindow;
        private uint _hostAcceleratorReadWindowStart;
        private uint _hostAcceleratorReadWindowEnd;
        private byte[]? _hostAcceleratorWriteWindow;
        private uint _hostAcceleratorWriteWindowStart;
        private uint _hostAcceleratorWriteWindowEnd;
        private HostAcceleratorMemoryKind _hostAcceleratorWriteWindowKind;
        private bool _strictCpuPhysicalDataMapping;
        private uint _nextHostTrapId = 1;
        private readonly AmigaChipset _chipset;

		internal event Action<uint, int>? JitEligibleMemoryWritten;

        event Action<uint, int>? IM68kJitBus.JitCodeRangeWritten
        {
			add => JitEligibleMemoryWritten += value;
			remove => JitEligibleMemoryWritten -= value;
        }

        public Bus(
            int chipRamSize = AmigaConstants.DefaultChipRamSize,
            IAmigaBusArbiter? arbiter = null,
            int expansionRamSize = 0,
            uint expansionRamBase = AmigaConstants.A500BootPseudoFastRamBase,
            int floppyDriveCount = 1,
            bool captureBusAccesses = true,
            bool enableLiveAgnusDma = true,
            bool enableLiveDisplayDma = true,
            int audioDmaMinimumPeriod = AmigaConstants.A500PalMinimumAudioDmaPeriod,
            int realFastRamSize = 0,
            uint realFastRamBase = AmigaConstants.A500RealFastRamBase,
            bool enableHardwareSpecialization = false,
            bool realTimeClockEnabled = false,
            Func<DateTimeOffset>? realTimeClockNowProvider = null,
            IEnumerable<AmigaHardfileConfiguration>? hardfiles = null,
            bool enableCopperQuiescentFastPath = false,
            bool enableDeferredCpuBusBatch = false,
            bool enableCopperQuiescentDiagnostics = false,
            bool forceCpuWaitSlotReference = false,
            long rtgVramSize = 0,
            AmigaChipset? chipset = null,
            bool enableDeferredCpuInternalNoBusWindow = false,
            int cpuEventJournalCapacity = CpuEventJournal.DefaultCapacity,
            bool enableDeferredCpuChipWriteJournal = false,
            bool enableDeferredCpuChipReadSegments = false,
            bool enableDeferredCpuCustomPointerWrites = false,
            bool enableDeferredCpuCustomCompositionWrites = false,
            bool enableDeferredCpuChipInstructionFetchBatch = false,
            bool enableDeferredCpuChipInstructionFetchShadow = false,
            AgnusBusArbitrationMode agnusBusArbitration = AgnusBusArbitrationMode.Legacy,
            bool enableAgnusLiveDisplayLedger = false,
            bool enableAgnusLiveCopper = false,
            bool enableAgnusLiveBlitter = false,
            bool enableAgnusLivePaula = false,
            bool enableAgnusLiveDisk = false)
        {
            var selectedChipset = chipset ?? AmigaChipset.OcsPal;
            if (selectedChipset.HasAgaComponent &&
                selectedChipset != AmigaChipset.AgaPal &&
                selectedChipset != AmigaChipset.AgaNtsc)
            {
                throw new NotSupportedException(
                    "AGA execution requires a matched Alice/Lisa chipset; mixed AGA and OCS/ECS components are not supported.");
            }

            _chipset = selectedChipset;
            _a1200PlatformIo = selectedChipset == AmigaChipset.AgaPal || selectedChipset == AmigaChipset.AgaNtsc
                ? new A1200PlatformIo()
                : null;
            if (enableAgnusLiveDisplayLedger && selectedChipset != AmigaChipset.OcsPal)
            {
                throw new NotSupportedException(
                    "G1L fixed display sampling is currently limited to A500 PAL OCS.");
            }

            if (enableAgnusLiveCopper && !enableAgnusLiveDisplayLedger)
            {
                throw new ArgumentException(
                    "G2L live Copper requires the accepted G1L fixed-display path.",
                    nameof(enableAgnusLiveCopper));
            }

            if (enableAgnusLiveBlitter && !enableAgnusLiveCopper)
            {
                throw new ArgumentException(
                    "G3L live blitter requires the accepted G2L live-Copper path.",
                    nameof(enableAgnusLiveBlitter));
            }

            if (enableAgnusLivePaula && !enableAgnusLiveBlitter)
            {
                throw new ArgumentException(
                    "G4L live Paula requires the accepted G3L live-blitter path.",
                    nameof(enableAgnusLivePaula));
            }

            if (enableAgnusLiveDisk && !enableAgnusLivePaula)
            {
                throw new ArgumentException(
                    "G5L live disk requires the accepted G4L live-Paula path.",
                    nameof(enableAgnusLiveDisk));
            }

            _customRegisterFile = new CustomRegisterFile(selectedChipset);
            if (!ChipDmaAddressing.IsStandardPhysicalSize(chipRamSize))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(chipRamSize),
                    chipRamSize,
                    "Chip RAM size must be 512 KiB, 1 MiB, or 2 MiB.");
            }

            if (!ChipDmaAddressing.SupportsPhysicalSize(selectedChipset.DmaChip, chipRamSize))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(chipRamSize),
                    chipRamSize,
                    "OCS Agnus supports at most 1 MiB of Chip RAM; select ECS Agnus for 2 MiB.");
            }

            if (expansionRamSize < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(expansionRamSize), expansionRamSize, "Expansion RAM size cannot be negative.");
            }

            if (realFastRamSize < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(realFastRamSize), realFastRamSize, "Real fast RAM size cannot be negative.");
            }

            if (rtgVramSize < 0 || rtgVramSize > 2L * 1024 * 1024 * 1024)
            {
                throw new ArgumentOutOfRangeException(nameof(rtgVramSize), rtgVramSize, "RTG VRAM size must be between 0 and 2 GiB.");
            }

            if (audioDmaMinimumPeriod <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(audioDmaMinimumPeriod), audioDmaMinimumPeriod, "Audio DMA minimum period must be positive.");
            }

            _rasterTiming = RasterTiming.For(selectedChipset.VideoStandard);
            _beamClock = new AgnusBeamClock(_rasterTiming);
            _chipDmaAddressing = new ChipDmaAddressing(selectedChipset.DmaChip);
            _agnusRegisters = new AgnusRegisterBank(selectedChipset.DmaChip, _chipDmaAddressing, _rasterTiming);
            PublishAgnusRegisterState(0);
            _chipRam = new AmigaChipRamBackend(
                chipRamSize,
                AmigaConstants.ChipRamCpuDecodeSize,
                CodeGenerationPageShift);
            _chipRamData = _chipRam.Data;
            _chipRamMask = _chipRam.Length - 1;
            ExpansionRamBase = expansionRamBase;
            RealFastRamPreferredBase = realFastRamBase;
            _expansionRam = new AmigaLinearRamBackend(expansionRamSize, ExpansionRamBase, CodeGenerationPageShift);
            _realFastRam = new AmigaLinearRamBackend(
                realFastRamSize,
                0,
                CodeGenerationPageShift,
                initiallyMapped: false);
            _autoconfigFastRam = realFastRamSize == 0
                ? null
                : new AutoconfigFastRamBoard(_realFastRam);
            _rtgVram = new RtgVramBackend(rtgVramSize);
            _autoconfigRtg = rtgVramSize == 0 ? null : new AutoconfigRtgBoard(_rtgVram);
            _rtgVram.AddressMapChanged += OnRtgVramAddressMapChanged;
            _hrmSlotEngine = new AgnusHrmSlotEngine(_rasterTiming, captureBusAccesses);
            _captureBusAccesses = captureBusAccesses;
            _liveAgnusDmaDefault = enableLiveAgnusDma;
            _hardwareSpecializationEnabled = enableHardwareSpecialization;
            _realTimeClock = realTimeClockEnabled ? new AmigaRealTimeClock(realTimeClockNowProvider) : null;
            ChipDmaAddressMask = _chipDmaAddressing.AddressMask;
            Arbiter = arbiter ?? new ZeroWaitBusArbiter();
            _useChipSlotScheduler = Arbiter is ZeroWaitBusArbiter zeroWaitForSlots &&
                zeroWaitForSlots.BaseAccessCycles == 0;
            // The legacy shortcut has not yet been proven cycle-identical after
            // the causal hardware executor takes ownership. Keep specialized
            // production on the authoritative scheduler path; bus-access capture
            // must remain observational there.
            _useFastZeroWaitAccesses = false;
            _useExactCpuChipSlotFastPath = ResolveExactCpuChipSlotFastPath();
            _exactCpuChipSlotFastPathEnabled = _useExactCpuChipSlotFastPath &&
                _useFastZeroWaitAccesses &&
                !captureBusAccesses;
            _usePaulaDmaFixedSlotFastPath = ResolvePaulaDmaFixedSlotFastPath();
            CopperQuiescentFastPathEnabled = enableCopperQuiescentFastPath;
            CopperQuiescentDiagnosticsEnabled = enableCopperQuiescentDiagnostics ||
                enableCopperQuiescentFastPath;
            _deferredCpuBusBatchEnabled = enableDeferredCpuBusBatch;
            _deferredCpuChipWriteJournalEnabled = enableDeferredCpuChipWriteJournal;
            _deferredCpuChipReadSegmentsEnabled = enableDeferredCpuChipReadSegments;
            _deferredCpuChipInstructionFetchBatchEnabled = enableDeferredCpuChipInstructionFetchBatch;
            _deferredCpuChipInstructionFetchShadowEnabled = enableDeferredCpuChipInstructionFetchShadow;
            _deferredCpuCustomPointerWritesEnabled = enableDeferredCpuCustomPointerWrites;
            _deferredCpuCustomCompositionWritesEnabled = enableDeferredCpuCustomCompositionWrites;
            _agnusBusArbitration = agnusBusArbitration;
            _agnusLiveDisplayLedgerEnabled = enableAgnusLiveDisplayLedger;
            _agnusLiveCopperEnabled = enableAgnusLiveCopper;
            _agnusLiveBlitterEnabled = enableAgnusLiveBlitter;
            _agnusLivePaulaEnabled = enableAgnusLivePaula;
            _agnusLiveDiskEnabled = enableAgnusLiveDisk;
            _deferredCpuInternalNoBusWindowEnabled = enableDeferredCpuInternalNoBusWindow;
            _forceCpuWaitSlotReference = forceCpuWaitSlotReference;
            Paula = new Paula(this);
            Disk = new AmigaDiskController(this, floppyDriveCount, enableHardwareSpecialization);
            CopperHdf = new CopperHdfController(hardfiles ?? Array.Empty<AmigaHardfileConfiguration>());
            var autoconfigBoards = new List<IAutoconfigBoard>(3);
            if (_autoconfigFastRam != null)
            {
                autoconfigBoards.Add(_autoconfigFastRam);
            }

            if (_autoconfigRtg != null)
            {
                autoconfigBoards.Add(_autoconfigRtg);
            }

            autoconfigBoards.Add(CopperHdf);
            _autoconfig = new AutoconfigChain(autoconfigBoards);
            _autoconfig.BoardConfigured += OnAutoconfigBoardConfigured;
            _autoconfig.AddressMapChanged += OnAutoconfigAddressMapChanged;
            _agnusBusExecutor = new AgnusBusExecutor(
                this,
                _hrmSlotEngine,
                cpuEventJournalCapacity);
            _agnusLiveSlotKernel = agnusBusArbitration == AgnusBusArbitrationMode.SlotKernel
                ? new AgnusLiveSlotKernel(this)
                : null;
            _agnusLiveFixedDisplaySlotKernel = enableAgnusLiveDisplayLedger
                ? new AgnusLiveFixedDisplaySlotKernel(this)
                : null;
            _agnusLiveCopperSlotKernel = enableAgnusLiveCopper
                ? new AgnusLiveCopperSlotKernel(this)
                : null;
            _agnusLiveBlitterSlotKernel = enableAgnusLiveBlitter
                ? new AgnusLiveBlitterSlotKernel(this)
                : null;
            _agnusLivePaulaSlotKernel = enableAgnusLivePaula
                ? new AgnusLivePaulaSlotKernel(this)
                : null;
            _agnusLiveDiskSlotKernel = enableAgnusLiveDisk
                ? new AgnusLiveDiskSlotKernel(this)
                : null;
            Display = new OcsDisplay(
                this,
                _agnusRegisters,
                selectedChipset,
                enableLiveDisplayDma,
                enableAgnusLiveDisplayLedger,
                enableAgnusLiveCopper);
            _diagnosticChipSlots = _hrmSlotEngine;
            Agnus = new AgnusBeamDmaScheduler(this, _diagnosticChipSlots);
            Blitter = new AmigaBlitter(this, enableHardwareSpecialization);
            PublishDmaconrState(0);
            PublishGamePortRegisterState(0);
            CiaA = new AmigaCia(AmigaCiaId.A, _rasterTiming);
            CiaB = new AmigaCia(AmigaCiaId.B, _rasterTiming);
            Keyboard = new AmigaKeyboard((rawKey, cycle) => CiaA.SetSerialData(rawKey, cycle, _pendingCiaInterrupts));
            _rasterlineScheduleCache = new AmigaRasterlineScheduleCache(this);
            _hardwareScheduler = new AmigaHardwareScheduler(this);
            _hrmSlotEngine.BeamPositionProvider = GetBeamPosition;
            _hrmSlotEngine.LineStartCycleProvider = GetLineStartCycle;
            _hrmSlotEngine.NextLineStartCycleProvider = GetNextLineStartCycle;
            _lineCycles = _beamClock.MaximumLineCycles;
            _beamClock.Reset();
            _nextVerticalBlankCycle = _beamClock.GetNextFrameStartCycle(0);
            _lastRasterAdvanceCycle = 0;
            ResetExternalResyncState();
            ResetHorizontalSyncCounter();
            ResetCiaAForHardwareReset();
            CiaB.Reset();
            LiveAgnusDmaEnabled = _liveAgnusDmaDefault;
            AudioDmaMinimumPeriod = audioDmaMinimumPeriod;
            ConfigureCopperStartBootstrap();
            RebuildCpuBusBankTable();
        }

        private static bool ResolveExactCpuChipSlotFastPath()
        {
            if (AppContext.TryGetSwitch(ExactCpuChipSlotFastPathSwitch, out var switchEnabled))
            {
                return switchEnabled;
            }

            var value = Environment.GetEnvironmentVariable(ExactCpuChipSlotFastPathEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(value))
            {
                return ExactCpuChipSlotFastPathDefault;
            }

            return value.Trim() switch
            {
                "1" => true,
                "true" => true,
                "TRUE" => true,
                "True" => true,
                "0" => false,
                "false" => false,
                "FALSE" => false,
                "False" => false,
                _ => ExactCpuChipSlotFastPathDefault
            };
        }

        private static bool ResolvePaulaDmaFixedSlotFastPath()
        {
            if (AppContext.TryGetSwitch(PaulaDmaFixedSlotFastPathSwitch, out var switchEnabled))
            {
                return switchEnabled;
            }

            var value = Environment.GetEnvironmentVariable(PaulaDmaFixedSlotFastPathEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(value))
            {
                return PaulaDmaFixedSlotFastPathDefault;
            }

            return value.Trim() switch
            {
                "1" => true,
                "true" => true,
                "TRUE" => true,
                "True" => true,
                "0" => false,
                "false" => false,
                "FALSE" => false,
                "False" => false,
                _ => PaulaDmaFixedSlotFastPathDefault
            };
        }

        internal AgnusBusExecutor CausalBusExecutor => _agnusBusExecutor;

        internal void CancelCausalDiskIntent()
        {
            if (_agnusBusExecutor?.ProductionEnabled == true)
            {
                _agnusBusExecutor.CancelDiskIntent();
            }
        }

        public Paula Paula { get; }

        public AmigaDiskController Disk { get; }

        public CopperHdfController CopperHdf { get; }

        public OcsDisplay Display { get; }

        internal AgnusRegisterBank AgnusRegisters => _agnusRegisters;

        internal RasterTiming RasterTiming => _rasterTiming;

        internal AgnusBeamDmaScheduler Agnus { get; }

        internal bool IsMandatoryRefreshSlot(long cycle)
            => _hrmSlotEngine.IsMandatoryRefreshSlot(cycle);

        internal bool IsCpuAccessibleSlot(long cycle)
            => _hrmSlotEngine.IsCpuAccessibleSlot(cycle);

        internal long FindNextFixedDmaSlot(long cycle, AgnusChipSlotOwner owner, int channel = -1)
            => _hrmSlotEngine.FindNextFixedDmaSlot(cycle, owner, channel);

        internal bool IsFixedDmaSlotForOwner(AgnusChipSlotOwner owner, long cycle, int channel = -1)
            => _hrmSlotEngine.IsFixedDmaSlotForOwner(owner, cycle, channel);

        public AmigaBlitter Blitter { get; }

        public IAmigaBusArbiter Arbiter { get; }

        public AmigaCia CiaA { get; }

        public AmigaCia CiaB { get; }

        public AmigaKeyboard Keyboard { get; }

        public bool AudioFilterEnabled { get; private set; }

        public bool GamePort0FirePressed
        {
            get => _gamePorts[0].PrimaryFirePressed;
            set
            {
                _gamePorts[0].PrimaryFirePressed = value;
                PublishGamePortRegisterState(_lastRasterAdvanceCycle);
            }
        }

        public bool GamePort1FirePressed
        {
            get => _gamePorts[1].PrimaryFirePressed;
            set
            {
                _gamePorts[1].PrimaryFirePressed = value;
                PublishGamePortRegisterState(_lastRasterAdvanceCycle);
            }
        }

        public bool GamePort0SecondFirePressed
        {
            get => _gamePorts[0].SecondFirePressed;
            set
            {
                _gamePorts[0].SecondFirePressed = value;
                PublishGamePortRegisterState(_lastRasterAdvanceCycle);
            }
        }

        public bool GamePort1SecondFirePressed
        {
            get => _gamePorts[1].SecondFirePressed;
            set
            {
                _gamePorts[1].SecondFirePressed = value;
                PublishGamePortRegisterState(_lastRasterAdvanceCycle);
            }
        }

        public byte[] ChipRam => _chipRam.Data;

        public byte[] ExpansionRam => _expansionRam.Data;

        public byte[] RealFastRam => _realFastRam.Data;

        internal RtgVramBackend RtgVram => _rtgVram;

        internal AutoconfigChain Autoconfig => _autoconfig;

        internal AutoconfigFastRamBoard? AutoconfigFastRam => _autoconfigFastRam;

        internal AutoconfigRtgBoard? AutoconfigRtg => _autoconfigRtg;

        public uint ChipDmaAddressMask { get; }

        public uint ExpansionRamBase { get; }

        public uint RealFastRamBase => _realFastRam.BaseAddress;

        public uint RealFastRamPreferredBase { get; }

        public bool RealTimeClockEnabled => _realTimeClock != null;

        public bool StrictCpuPhysicalDataMapping
        {
            get => _strictCpuPhysicalDataMapping;
            set
            {
                if (_strictCpuPhysicalDataMapping == value)
                {
                    return;
                }

                _strictCpuPhysicalDataMapping = value;
                _cpuPhysicalAddressMapGeneration++;
            }
        }

        public IReadOnlyList<CustomRegisterWrite> CustomRegisterWrites => _customRegisterWrites;

        internal IReadOnlyList<AgaUnsupportedFeatureTrace> AgaUnsupportedFeatureTrace => _agaUnsupportedFeatureTrace;

        internal void ConfigureAgaUnsupportedFeatureTrace(Func<uint> programCounterProvider)
            => _agaTraceProgramCounterProvider = programCounterProvider ?? throw new ArgumentNullException(nameof(programCounterProvider));

        private void TraceUnsupportedAgaFeature(ushort register, ushort value, long cycle, string feature)
        {
            if (_agaUnsupportedFeatureTrace.Count >= MaxAgaUnsupportedFeatureTraceEntries)
            {
                return;
            }

            var beam = _beamClock.GetPosition(Math.Max(0, cycle));
            _agaUnsupportedFeatureTrace.Add(new AgaUnsupportedFeatureTrace(
                cycle,
                beam.BeamLine,
                beam.BeamHorizontal,
                _agaTraceProgramCounterProvider?.Invoke() ?? 0,
                register,
                value,
                feature));
        }

        internal AmigaChipset Chipset => _chipset;

        internal IReadOnlyList<CustomRegisterRead> CustomRegisterReads => _customRegisterReads;

        internal CustomRegisterFileSnapshot CaptureCustomRegisterFileSnapshot()
            => _customRegisterFile.CaptureSnapshot();

        internal bool CanCopperWriteCustomRegister(ushort offset, ushort copcon)
            => _customRegisterFile.CanCopperWrite(offset, copcon);

        internal bool StopsCopperAtCustomRegister(ushort offset, ushort copcon)
            => _customRegisterFile.StopsCopper(offset, copcon);

        internal IReadOnlyList<CustomRegisterRead> CustomRegisterReadTrace
        {
            get
            {
                if (_customRegisterReadTrace != null)
                {
                    return _customRegisterReadTrace;
                }

                return Array.Empty<CustomRegisterRead>();
            }
        }

        public IReadOnlyList<AmigaBusAccessResult> BusAccesses => _busAccesses;

        internal long ExternalResetCount => _externalResetCount;


        internal bool BusAccessCaptureEnabled => _captureBusAccesses;

        internal IReadOnlyList<AmigaCpuBusPhaseTrace> CpuBusPhases => _cpuBusPhases;

        internal void SetCpuInstructionRetirementObserver(
            Action<M68kInstructionRetirementTrace>? observer)
            => _cpuInstructionRetirementObserver = observer;

        internal void SetCpuBusPhaseObserver(Action<AmigaCpuBusPhaseTrace>? observer)
            => _cpuBusPhaseObserver = observer;

        internal IReadOnlyList<CpuChipRamWriteTrace> CpuChipRamWriteTrace
        {
            get
            {
                if (_cpuChipRamWriteTrace != null)
                {
                    return _cpuChipRamWriteTrace;
                }

                return Array.Empty<CpuChipRamWriteTrace>();
            }
        }

        internal void CaptureCpuChipRamWriteTrace(uint startAddress, uint byteCount, int capacity)
        {
            if (byteCount == 0)
            {
                _cpuChipRamWriteTrace = null;
                _cpuChipRamWriteTraceStart = 0;
                _cpuChipRamWriteTraceEndExclusive = 0;
                return;
            }

            _cpuChipRamWriteTrace = new BoundedCpuChipRamWriteTraceLog(capacity);
            _cpuChipRamWriteTraceStart = startAddress;
            _cpuChipRamWriteTraceEndExclusive = startAddress + byteCount;
        }

        internal void ResetBusVisibleWriteTrace()
        {
            _customRegisterWrites.Clear();
            _cpuChipRamWriteTrace?.Clear();
        }

        internal void CaptureCustomRegisterReadTrace(ushort startOffset, ushort byteCount, int capacity)
        {
            if (byteCount == 0)
            {
                _customRegisterReadTrace = null;
                _customRegisterReadTraceStart = 0;
                _customRegisterReadTraceEndExclusive = 0;
                return;
            }

            _customRegisterReadTrace = new BoundedReadLog(capacity);
            _customRegisterReadTraceStart = (ushort)(startOffset & 0x01FE);
            _customRegisterReadTraceEndExclusive = (ushort)(_customRegisterReadTraceStart + byteCount);
        }

        public bool DiskDivergenceTraceEnabled => Disk.DivergenceTraceEnabled;

        public long CiaBTimerAIntervalCycles => CiaB.TimerAIntervalCycles;

        internal bool LiveAgnusDmaEnabled { get; private set; }

        internal AgnusBusArbitrationMode AgnusBusArbitration => _agnusBusArbitration;

        internal bool AgnusSlotKernelSelected =>
            _agnusBusArbitration == AgnusBusArbitrationMode.SlotKernel;

        internal bool AgnusLiveDisplayLedgerEnabled =>
            _agnusLiveDisplayLedgerEnabled;

        internal bool AgnusLiveCopperEnabled =>
            _agnusLiveCopperEnabled;

        internal bool AgnusLiveBlitterEnabled =>
            _agnusLiveBlitterEnabled;

        internal bool AgnusLivePaulaEnabled =>
            _agnusLivePaulaEnabled;

        internal bool AgnusLiveDiskEnabled =>
            _agnusLiveDiskEnabled;

        internal AgnusLiveSlotKernelDiagnostics AgnusLiveSlotKernelDiagnostics =>
            _agnusLiveSlotKernel?.CaptureDiagnostics() ?? default;

        internal AgnusLiveFixedDisplayDiagnostics AgnusLiveFixedDisplayDiagnostics =>
            _agnusLiveFixedDisplaySlotKernel?.CaptureDiagnostics() ?? default;

        internal AgnusLiveCopperDiagnostics AgnusLiveCopperDiagnostics =>
            _agnusLiveCopperSlotKernel?.CaptureDiagnostics(
                Display.CaptureLiveCopperDeviceDiagnostics()) ?? default;

        internal AgnusLiveBlitterDiagnostics AgnusLiveBlitterDiagnostics =>
            _agnusLiveBlitterSlotKernel?.CaptureDiagnostics(
                Blitter.CaptureLiveBlitterDeviceDiagnostics()) ?? default;

        internal AgnusLivePaulaDiagnostics AgnusLivePaulaDiagnostics =>
            _agnusLivePaulaSlotKernel?.CaptureDiagnostics(
                Paula.CaptureLivePaulaDeviceDiagnostics()) ?? default;

        internal AgnusLiveDiskDiagnostics AgnusLiveDiskDiagnostics =>
            _agnusLiveDiskSlotKernel?.CaptureDiagnostics(
                Disk.CaptureLiveDiskDeviceDiagnostics()) ?? default;

        internal ulong CapturedFixedDisplayWordHash =>
            _capturedFixedDisplayWordHash;

        internal int CapturedFixedDisplayWordCount =>
            _capturedFixedDisplayWordCount;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryCommitLiveFixedDisplayRequest(
            IAgnusLiveSlotRequester requester,
            out long observedSlotCycle)
        {
            if (_agnusLiveFixedDisplaySlotKernel == null)
            {
                throw new InvalidOperationException(
                    "The G1L fixed-display slot kernel is not enabled.");
            }

            return _agnusLiveFixedDisplaySlotKernel.TryCommitPendingRead(
                requester,
                out observedSlotCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryCommitLiveCopperRequest(
            IAgnusLiveSlotRequester requester,
            out long observedSlotCycle)
        {
            if (_agnusLiveCopperSlotKernel == null)
            {
                throw new InvalidOperationException(
                    "The G2L live Copper slot kernel is not enabled.");
            }

            return _agnusLiveCopperSlotKernel.TryCommitPendingWord(
                requester,
                out observedSlotCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void CommitLiveCopperTransition(IAgnusLiveSlotRequester requester)
        {
            if (_agnusLiveCopperSlotKernel == null)
            {
                throw new InvalidOperationException(
                    "The G2L live Copper slot kernel is not enabled.");
            }

            _agnusLiveCopperSlotKernel.CommitPendingTransition(requester);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void RecordPrevalidatedLiveCopperTransitionCommit()
        {
            if (_agnusLiveCopperSlotKernel == null)
            {
                throw new InvalidOperationException(
                    "The G2L live Copper slot kernel is not enabled.");
            }

            _agnusLiveCopperSlotKernel.RecordPrevalidatedTransitionCommit();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryCommitLiveBlitterRequest(
            IAgnusLiveSlotRequester requester,
            out long observedSlotCycle)
        {
            if (_agnusLiveBlitterSlotKernel == null)
            {
                throw new InvalidOperationException(
                    "The G3L live blitter slot kernel is not enabled.");
            }

            return _agnusLiveBlitterSlotKernel.TryCommitPendingWord(
                requester,
                out observedSlotCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void CommitLiveBlitterTransition(IAgnusLiveSlotRequester requester)
        {
            if (_agnusLiveBlitterSlotKernel == null)
            {
                throw new InvalidOperationException(
                    "The G3L live blitter slot kernel is not enabled.");
            }

            _agnusLiveBlitterSlotKernel.CommitPendingTransition(requester);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryCommitLivePaulaRequest(
            IAgnusLiveSlotRequester requester,
            out long observedSlotCycle)
        {
            if (_agnusLivePaulaSlotKernel == null)
            {
                throw new InvalidOperationException(
                    "The G4L live Paula slot kernel is not enabled.");
            }

            return _agnusLivePaulaSlotKernel.TryCommitPendingWord(
                requester,
                out observedSlotCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryCommitLivePaulaRequestAtSlot(
            IAgnusLiveSlotRequester requester,
            long slotCycle,
            out long observedSlotCycle)
        {
            if (_agnusLivePaulaSlotKernel == null)
            {
                throw new InvalidOperationException(
                    "The G4L live Paula slot kernel is not enabled.");
            }

            return _agnusLivePaulaSlotKernel.TryCommitPendingWordAtSlot(
                requester,
                slotCycle,
                out observedSlotCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryCommitLiveDiskRequest(
            IAgnusLiveSlotRequester requester,
            out long observedSlotCycle)
        {
            if (_agnusLiveDiskSlotKernel == null)
            {
                throw new InvalidOperationException(
                    "The G5L live disk slot kernel is not enabled.");
            }

            return _agnusLiveDiskSlotKernel.TryCommitPendingWord(
                requester,
                out observedSlotCycle);
        }

        internal bool CopperQuiescentFastPathEnabled { get; }

        internal bool CopperQuiescentDiagnosticsEnabled { get; }

        internal long DeferredCpuBusBatchAttempts => _deferredCpuBusBatchAttempts;

        internal long DeferredCpuBusBatchUsed => _deferredCpuBusBatchUsed;

        internal long DeferredCpuBusBatchInstructions => _deferredCpuBusBatchInstructions;

        internal long DeferredCpuBusBatchSkippedInstructionFlushes => _deferredCpuBusBatchSkippedInstructionFlushes;

        internal long DeferredCpuBusBatchFlushes => _deferredCpuBusBatchFlushes;
        internal long DeferredCpuTimingProjectionAttempts => _deferredCpuTimingProjectionAttempts;
        internal M68kDeferredCpuBusCheckpoint LastDeferredCpuBusCheckpoint =>
            _lastDeferredCpuBusCheckpoint;
        internal M68kDeferredCpuBusCheckpoint PreviousDeferredCpuBusCheckpoint =>
            _previousDeferredCpuBusCheckpoint;
        internal void InvalidateDeferredCpuChipFetchLeaseForTest()
            => _deferredCpuChipFetchLeaseActive = false;
        internal long DeferredCpuInstructionPublicationPhaseSlip =>
            _deferredCpuInstructionPublicationPhaseSlip;

        internal long DeferredCpuProjectedMaxRetireDelay =>
            _deferredCpuProjectedMaxRetireDelay;

        internal long DeferredCpuProjectedMaxRetireVirtualCycle =>
            _deferredCpuProjectedMaxRetireVirtualCycle;

        internal long DeferredCpuProjectedMaxRetireDependencyCompletedCycle =>
            _deferredCpuProjectedMaxRetireDependencyCompletedCycle;

        internal ulong DeferredCpuProjectedMaxRetireDependencyToken =>
            _deferredCpuProjectedMaxRetireDependencyToken;

        internal int DeferredCpuProjectedMaxRetireJournalCount =>
            _deferredCpuProjectedMaxRetireJournalCount;

        internal long DeferredCpuProjectedLastVirtualCycle =>
            _deferredCpuProjectedLastVirtualCycle;

        internal long DeferredCpuProjectedLastDependencyCompletedCycle =>
            _deferredCpuProjectedLastDependencyCompletedCycle;

        internal ulong DeferredCpuProjectedLastDependencyToken =>
            _deferredCpuProjectedLastDependencyToken;

        internal int DeferredCpuProjectedLastJournalCount =>
            _deferredCpuProjectedLastJournalCount;

        internal int DeferredCpuProjectedLastEntryCount =>
            _deferredCpuProjectedLastEntryCount;

        internal int DeferredCpuProjectedLastRejectReason =>
            _deferredCpuProjectedLastRejectReason;

        internal int DeferredCpuProjectedLastCpuEventCount =>
            _deferredCpuProjectedLastCpuEventCount;

        internal int DeferredCpuProjectedLastFailedIndex =>
            _deferredCpuProjectedLastFailedIndex;

        internal long DeferredCpuProjectedLastFailedRequestedCycle =>
            _deferredCpuProjectedLastFailedRequestedCycle;

        internal int DeferredCpuProjectedLastUnsupported =>
            _deferredCpuProjectedLastUnsupported;
        internal long DeferredCpuInstructionPublicationPhaseSlipGroup =>
            _deferredCpuInstructionPublicationPhaseSlipGroup;

        internal ulong DeferredCpuInstructionPublicationPhaseSlipToken =>
            _deferredCpuInstructionPublicationPhaseSlipToken;

        internal long DeferredCpuInstructionPublicationPhaseSlipVirtualReadyCycle =>
            _deferredCpuInstructionPublicationPhaseSlipVirtualReadyCycle;

        internal long DeferredCpuInstructionPublicationPhaseSlipActualReadyCycle =>
            _deferredCpuInstructionPublicationPhaseSlipActualReadyCycle;

        internal M68kInstructionFetchPublicationContext
            DeferredCpuInstructionPublicationPhaseSlipContext =>
                _deferredCpuInstructionPublicationPhaseSlipContext;
        internal M68kInstructionFetchPublicationContext
            DeferredCpuInstructionFetchLastCapturedPublicationContext =>
                _deferredCpuInstructionFetchLastCapturedPublicationContext;
        internal long DeferredCpuTimingProjectionSupported => _deferredCpuTimingProjectionSupported;
        internal long DeferredCpuTimingProjectionMatches => _deferredCpuTimingProjectionMatches;
        internal long DeferredCpuTimingProjectionMismatches => _deferredCpuTimingProjectionMismatches;
        internal string DeferredCpuTimingProjectionFirstMismatch => _deferredCpuTimingProjectionFirstMismatch;

        internal long DeferredCpuBusBatchExitTargetCycle => _deferredCpuBusBatchExitTargetCycle;

        internal long DeferredCpuBusBatchExitMaxInstructions => _deferredCpuBusBatchExitMaxInstructions;

        internal long DeferredCpuBusBatchExitChipVisibleAccess => _deferredCpuBusBatchExitChipVisibleAccess;

        internal long DeferredCpuBusBatchExitPcLeftFastWindow => _deferredCpuBusBatchExitPcLeftFastWindow;

        internal long DeferredCpuBusBatchExitException => _deferredCpuBusBatchExitException;

        internal long DeferredCpuBusBatchExitUnsupported => _deferredCpuBusBatchExitUnsupported;

        internal long DeferredCpuBusBatchWakeTargetCycle => _deferredCpuBusBatchWakeTargetCycle;

        internal long DeferredCpuBusBatchWakePendingInterrupt => _deferredCpuBusBatchWakePendingInterrupt;

        internal long DeferredCpuBusBatchWakeVerticalBlank => _deferredCpuBusBatchWakeVerticalBlank;

        internal long DeferredCpuBusBatchWakeHorizontalSyncTod => _deferredCpuBusBatchWakeHorizontalSyncTod;

        internal long DeferredCpuBusBatchWakeCiaTimer => _deferredCpuBusBatchWakeCiaTimer;

        internal long DeferredCpuBusBatchWakeDisk => _deferredCpuBusBatchWakeDisk;

        internal long DeferredCpuBusBatchWakePaula => _deferredCpuBusBatchWakePaula;

        internal long DeferredCpuBusBatchWakeCopper => _deferredCpuBusBatchWakeCopper;

        internal long DeferredCpuBusBatchWakeBlitter => _deferredCpuBusBatchWakeBlitter;

        internal long DeferredCpuBusBatchDiskWakePendingDma => _deferredCpuBusBatchDiskWakePendingDma;

        internal long DeferredCpuBusBatchDiskWakeActiveDmaProgress => _deferredCpuBusBatchDiskWakeActiveDmaProgress;

        internal long DeferredCpuBusBatchDiskWakeActiveDmaCompletion => _deferredCpuBusBatchDiskWakeActiveDmaCompletion;

        internal long DeferredCpuBusBatchDiskWakeSyncCandidate => _deferredCpuBusBatchDiskWakeSyncCandidate;

        internal long DeferredCpuBusBatchDiskWakeIndexPulse => _deferredCpuBusBatchDiskWakeIndexPulse;

        internal long DeferredCpuBusBatchDiskWakePassiveByteReady => _deferredCpuBusBatchDiskWakePassiveByteReady;

        internal long DeferredCpuBusBatchDiskWakeUnknown => _deferredCpuBusBatchDiskWakeUnknown;

        internal long DeferredCpuInternalNoBusWindowAttempts => _deferredCpuInternalNoBusWindowAttempts;

        internal long DeferredCpuInternalNoBusWindowUsed => _deferredCpuInternalNoBusWindowUsed;

        internal long DeferredCpuInternalNoBusWindowTotalCycles => _deferredCpuInternalNoBusWindowTotalCycles;

        internal long DeferredCpuInternalNoBusWindowAdvancedCycles => _deferredCpuInternalNoBusWindowAdvancedCycles;

        internal long DeferredCpuInternalNoBusWindowMultiply => _deferredCpuInternalNoBusWindowMultiply;

        internal long DeferredCpuInternalNoBusWindowDivide => _deferredCpuInternalNoBusWindowDivide;

        internal long DeferredCpuInternalNoBusWindowWakeTargetCycle => _deferredCpuInternalNoBusWindowWakeTargetCycle;

        internal long DeferredCpuInternalNoBusWindowWakePendingInterrupt => _deferredCpuInternalNoBusWindowWakePendingInterrupt;

        internal long DeferredCpuInternalNoBusWindowWakeVerticalBlank => _deferredCpuInternalNoBusWindowWakeVerticalBlank;

        internal long DeferredCpuInternalNoBusWindowWakeHorizontalSyncTod => _deferredCpuInternalNoBusWindowWakeHorizontalSyncTod;

        internal long DeferredCpuInternalNoBusWindowWakeCiaTimer => _deferredCpuInternalNoBusWindowWakeCiaTimer;

        internal long DeferredCpuInternalNoBusWindowWakeDisk => _deferredCpuInternalNoBusWindowWakeDisk;

        internal long DeferredCpuInternalNoBusWindowWakePaula => _deferredCpuInternalNoBusWindowWakePaula;

        internal long DeferredCpuInternalNoBusWindowWakeCopper => _deferredCpuInternalNoBusWindowWakeCopper;

        internal long DeferredCpuInternalNoBusWindowWakeBlitter => _deferredCpuInternalNoBusWindowWakeBlitter;

        internal bool LiveDisplayDmaEnabled => Display.LiveDmaEnabled;

        internal bool DeferredCpuChipInstructionFetchBatchEnabled =>
            _deferredCpuChipInstructionFetchBatchEnabled;

        internal bool DeferredCpuChipInstructionFetchShadowEnabled =>
            _deferredCpuChipInstructionFetchShadowEnabled;

        internal long DeferredCpuChipInstructionFetchShadowAttempts =>
            _deferredCpuChipInstructionFetchShadowAttempts;

        internal long DeferredCpuChipInstructionFetchShadowSupported =>
            _deferredCpuChipInstructionFetchShadowSupported;

        internal long DeferredCpuChipInstructionFetchShadowMismatches =>
            _deferredCpuChipInstructionFetchShadowMismatches;

        internal string DeferredCpuChipInstructionFetchShadowFirstMismatch =>
            _deferredCpuChipInstructionFetchShadowFirstMismatch;

        internal long DeferredCpuChipFetchAdmissionAttempts => _deferredCpuChipFetchAdmissionAttempts;
        internal long DeferredCpuChipFetchAdmissionInactive => _deferredCpuChipFetchAdmissionInactive;
        internal long DeferredCpuChipFetchAdmissionEnvironment => _deferredCpuChipFetchAdmissionEnvironment;
        internal long DeferredCpuChipFetchAdmissionMapping => _deferredCpuChipFetchAdmissionMapping;
        internal long DeferredCpuChipFetchAdmissionMixedJournal => _deferredCpuChipFetchAdmissionMixedJournal;
        internal long DeferredCpuChipFetchAdmissionCapacity => _deferredCpuChipFetchAdmissionCapacity;
        internal long DeferredCpuChipFetchAdmissionLeaseRejected => _deferredCpuChipFetchAdmissionLeaseRejected;
        internal long DeferredCpuChipFetchAdmissionProofRejected => _deferredCpuChipFetchAdmissionProofRejected;
        internal long DeferredCpuChipFetchAdmissionAccepted => _deferredCpuChipFetchAdmissionAccepted;
        internal long DeferredCpuChipFetchFixedPlanFirstRejects =>
            _deferredCpuChipFetchFixedPlanFirstRejects;
        internal long DeferredCpuChipFetchFixedPlanRejectBatchActive =>
            _deferredCpuChipFetchFixedPlanRejectBatchActive;
        internal long DeferredCpuChipFetchFixedPlanRejectExecutionStarted =>
            _deferredCpuChipFetchFixedPlanRejectExecutionStarted;
        internal long DeferredCpuChipFetchFixedPlanRejectJournalEmpty =>
            _deferredCpuChipFetchFixedPlanRejectJournalEmpty;
        internal long DeferredCpuChipFetchFixedPlanRejectJournalNonEmpty =>
            _deferredCpuChipFetchFixedPlanRejectJournalNonEmpty;
        internal long DeferredCpuChipFetchFixedPlanRejectRebased =>
            _deferredCpuChipFetchFixedPlanRejectRebased;
        internal string DeferredCpuChipFetchFixedPlanFirstTrace =>
            _deferredCpuChipFetchFixedPlanFirstTrace;

        internal int AudioDmaMinimumPeriod { get; }

        internal void ConfigureDiskDivergenceTrace(string backend, Func<AmigaDiskTraceCpuContext>? cpuContextProvider)
            => Disk.ConfigureDivergenceTrace(backend, cpuContextProvider);

        public void Dispose()
            => CopperHdf.Dispose();

        private void OnAutoconfigBoardConfigured(IAutoconfigBoard board)
        {
            if (ReferenceEquals(board, CopperHdf))
            {
                CopperHdf.InstallBootstrapTraps(this);
            }
        }

        private void OnAutoconfigAddressMapChanged()
        {
            UpdateRtgVramActivation();
            InvalidateInstructionFetchWindows();
            RebuildCpuBusBankTable();
        }

        private void OnRtgVramAddressMapChanged()
        {
            InvalidateInstructionFetchWindows();
            RebuildCpuBusBankTable();
        }

        private void UpdateRtgVramActivation()
        {
            var shouldBeActive = _autoconfigRtg?.IsConfigured == true;
            if (shouldBeActive)
            {
                _rtgVram.Activate();
            }
            else if (_rtgVram.Active)
            {
                _rtgVram.Deactivate(clear: false);
            }
        }

        internal void ConfigureAutoconfigFastRamForHost()
        {
            if (_autoconfigFastRam == null)
            {
                return;
            }

            if (!_autoconfig.ConfigureBoardForHost(_autoconfigFastRam, RealFastRamPreferredBase))
            {
                throw new AmigaEmulationException(
                    "CopperStart could not assign the Autoconfig fast-RAM board because it is not first in the configuration chain.");
            }
        }

        internal void ConfigureAutoconfigRtgForHost(uint baseAddress = 0x00E9_0000u)
        {
            if (_autoconfigRtg == null)
            {
                return;
            }

            if (!_autoconfig.ConfigureBoardForHost(_autoconfigRtg, baseAddress))
            {
                throw new AmigaEmulationException(
                    "CopperStart could not assign the RTG Autoconfig board because it is not next in the configuration chain.");
            }
        }

        internal void AttachRtgFirmware(IAmigaRtgFirmwareProvider firmware)
        {
            if (_autoconfigRtg == null)
            {
                throw new InvalidOperationException("RTG firmware requires a configured RTG VRAM device.");
            }

            _autoconfigRtg.AttachFirmware(this, firmware);
        }

        internal uint AllocateRtgVram(long byteCount)
            => _rtgVram.Allocate(byteCount);

        internal bool FreeRtgVram(uint address)
            => _rtgVram.Free(address);

        internal void EnableLiveAgnusDma()
        {
            LiveAgnusDmaEnabled = true;
        }

        internal void SetLiveAgnusDmaEnabled(bool enabled)
        {
            LiveAgnusDmaEnabled = enabled;
        }

        public long NextChipSlotCycle(long cycle)
        {
            System.Diagnostics.Debug.Assert(cycle >= 0, "Agnus slot cycles must be non-negative.");
            return AgnusChipSlotScheduler.AlignToSlot(cycle);
        }

        internal long FindHrmDmaCandidate(long requestedCycle)
        {
            System.Diagnostics.Debug.Assert(requestedCycle >= 0, "Agnus DMA candidate cycles must be non-negative.");
            var candidate = NextChipSlotCycle(requestedCycle);
            while (_hrmSlotEngine.IsReserved(candidate))
            {
                candidate += AgnusChipSlotScheduler.SlotCycles;
            }

            return candidate;
        }

        internal bool IsHrmChipSlotReserved(long cycle)
        {
            return _hrmSlotEngine.IsReserved(cycle);
        }

        public void Reset()
        {
            _chipRam.ClearData();
            _expansionRam.ClearData();
            _autoconfig.ColdReset();
            _hostTrapStubs.Clear();
            _relocatableHostTrapStubs.Clear();
            ConfigureCopperStartBootstrap();
            _hostTrapStubAddresses.Clear();
            Array.Clear(_hostTrapStubPages);
            _nextHostTrapId = 1;
            _autoconfigRtg?.RefreshFirmwareAttachment(this);
            _mappedMemory.Clear();
            _externalResetCount = 0;
            _romOverlayEnabled = true;
            InvalidateInstructionFetchWindows();
            StrictCpuPhysicalDataMapping = false;
            _pendingCiaInterrupts.Clear();
            _busAccesses.Clear();
            _capturedFixedDisplayWordHash = FixedDisplayWordHashOffset;
            _capturedFixedDisplayWordCount = 0;
            _cpuBusPhases.Clear();
            _customRegisterReads.Clear();
            _customRegisterWrites.Clear();
            _customRegisterFile.Reset();
            _a1200PlatformIo?.Reset();
            _lastCpuBusAccess = null;
            _lastCpuBusGrantedSlot = null;
            ResetChipDataBusLatch();
            ResetDeferredCpuBusBatchState(resetCounters: true);
            ClearChipSlots();
            _agnusLiveFixedDisplaySlotKernel?.Reset();
            _agnusLiveCopperSlotKernel?.Reset();
            _agnusLiveBlitterSlotKernel?.Reset();
            _agnusLivePaulaSlotKernel?.Reset();
            _agnusLiveDiskSlotKernel?.Reset();
            _agnusLiveSlotKernel?.Reset();
            LiveAgnusDmaEnabled = _liveAgnusDmaDefault;
            _realTimeClock?.ResetControlRegisters();
            ResetCiaAForHardwareReset();
            CiaB.Reset();
            Keyboard.Reset();
            foreach (var gamePort in _gamePorts)
            {
                gamePort.Reset();
            }
            PublishGamePortRegisterState(0);

            Paula.Reset();
            Disk.Reset();
            _agnusRegisters.Reset();
            PublishAgnusRegisterState(0);
            Display.Reset();
            Agnus.Reset();
            Blitter.Reset();
            _agnusBusExecutor.Reset();
            _beamClock.Reset();
            _lineCycles = _beamClock.MaximumLineCycles;
            _nextVerticalBlankCycle = _beamClock.GetNextFrameStartCycle(0);
            _lastRasterAdvanceCycle = 0;
            ResetExternalResyncState();
            ResetHorizontalSyncCounter();
            _rasterlineScheduleCache.Reset();
            _hardwareScheduler.Reset();
            RebuildCpuBusBankTable();
        }

        public void MoveGamePortMouse(int port, int deltaX, int deltaY)
        {
            var gamePort = GetGamePort(port);
            gamePort.MouseXCounter = unchecked((byte)(gamePort.MouseXCounter + deltaX));
            gamePort.MouseYCounter = unchecked((byte)(gamePort.MouseYCounter + deltaY));
            PublishGamePortRegisterState(_lastRasterAdvanceCycle);
        }

        public void SetGamePortJoystick(int port, bool up, bool down, bool left, bool right)
        {
            var gamePort = GetGamePort(port);
            gamePort.JoystickUp = up;
            gamePort.JoystickDown = down;
            gamePort.JoystickLeft = left;
            gamePort.JoystickRight = right;
            PublishGamePortRegisterState(_lastRasterAdvanceCycle);
        }

        public uint RegisterHostGateway(uint address, Action<M68kCpuState> callback)
            => RegisterHostGateway(address, state => { callback(state); return M68kHostGatewayResult.Completed; });

        public uint RegisterHostGateway(uint address, Func<M68kCpuState, M68kHostGatewayResult> callback)
        {
            var token = AllocateHostGatewayToken();
            _hostTrapStubs[address] = new HostGatewayStub(address, token, callback ?? throw new ArgumentNullException(nameof(callback)));
            AddHostTrapStubAddress(address);
            MarkHostTrapStubPages(address);
            InvalidateInstructionFetchWindows();
            RebuildCpuBusBanksForHostGateway(address);
			JitEligibleMemoryWritten?.Invoke(address, HostGatewayInstructionLength);
            return token;
        }

        internal HostGatewayInterposition InterposeHostGateway(
            uint address,
            Func<M68kCpuState, Func<M68kCpuState, M68kHostGatewayResult>, M68kHostGatewayResult> interceptor)
        {
            ArgumentNullException.ThrowIfNull(interceptor);
            if (!_hostTrapStubs.TryGetValue(address, out var previous))
                throw new InvalidOperationException(
                    $"No host gateway exists at 0x{address:X8} to interpose.");
            var token = RegisterHostGateway(
                address,
                state => interceptor(state, previous.Callback));
            return new HostGatewayInterposition(this, address, token, previous);
        }

        internal void RestoreHostGatewayInterposition(
            uint address,
            uint token,
            HostGatewayStub previous)
        {
            if (!_hostTrapStubs.TryGetValue(address, out var current) ||
                current.Token != token)
            {
                throw new InvalidOperationException(
                    $"Host gateway interposition at 0x{address:X8} is no longer current.");
            }
            _hostTrapStubs[address] = previous;
            AddHostTrapStubAddress(address);
            MarkHostTrapStubPages(address);
            InvalidateInstructionFetchWindows();
            RebuildCpuBusBanksForHostGateway(address);
			JitEligibleMemoryWritten?.Invoke(address, HostGatewayInstructionLength);
        }

        /// <summary>
        /// Overlays an executable ROM location with a host gateway while retaining the
        /// original bytes for diagnostics and later restoration.
        /// </summary>
        public HostGatewayOverlay InstallHostGatewayOverlay(uint address, Action<M68kCpuState> callback)
            => InstallHostGatewayOverlay(address, state => { callback(state); return M68kHostGatewayResult.Completed; });

        public HostGatewayOverlay InstallHostGatewayOverlay(uint address, Func<M68kCpuState, M68kHostGatewayResult> callback)
        {
            var originalBytes = new byte[HostGatewayInstructionLength];
            for (var offset = 0; offset < originalBytes.Length; offset++)
            {
                originalBytes[offset] = ReadRawByte(address + (uint)offset);
            }

            return new HostGatewayOverlay(this, address, RegisterHostGateway(address, callback), originalBytes);
        }

        public uint RegisterRelocatableHostGateway(Action<M68kCpuState> callback)
            => RegisterRelocatableHostGateway(state => { callback(state); return M68kHostGatewayResult.Completed; });

        public uint RegisterRelocatableHostGateway(Func<M68kCpuState, M68kHostGatewayResult> callback)
        {
            var token = AllocateHostGatewayToken();
            _relocatableHostTrapStubs[token] = callback ?? throw new ArgumentNullException(nameof(callback));
            return token;
        }

        public bool TryInvokeHostGateway(uint instructionProgramCounter, uint token, M68kCpuState state)
            => InvokeHostGateway(instructionProgramCounter, token, state).Handled;

        public M68kHostGatewayInvocation InvokeHostGateway(uint instructionProgramCounter, uint token, M68kCpuState state)
        {
            if (_hostTrapStubs.TryGetValue(instructionProgramCounter, out var stub) &&
                stub.Token == token)
            {
                return new M68kHostGatewayInvocation(true, stub.Callback(state));
            }

            if (_relocatableHostTrapStubs.TryGetValue(token, out var callback) &&
                TryReadRelocatableHostGatewayToken(instructionProgramCounter, out var actualToken) &&
                actualToken == token)
            {
                return new M68kHostGatewayInvocation(true, callback(state));
            }

            return default;
        }

        public bool HasHostGateway(uint address)
        {
            return _hostTrapStubs.ContainsKey(address) ||
                TryReadRelocatableHostGatewayToken(address, out _);
        }

        public void RemoveHostGateway(uint address, uint token)
        {
            if (!_hostTrapStubs.TryGetValue(address, out var stub) || stub.Token != token)
            {
                return;
            }

            _hostTrapStubs.Remove(address);
            _hostTrapStubAddresses.Remove(address);
            Array.Clear(_hostTrapStubPages);
            foreach (var gatewayAddress in _hostTrapStubAddresses)
            {
                MarkHostTrapStubPages(gatewayAddress);
            }

            InvalidateInstructionFetchWindows();
            RebuildCpuBusBanksForHostGateway(address);
			JitEligibleMemoryWritten?.Invoke(address, HostGatewayInstructionLength);
        }

        private uint AllocateHostGatewayToken()
        {
            var token = _nextHostTrapId++;
            if (token == CopperStartBootstrapToken) token = _nextHostTrapId++;
            if (token == 0)
            {
                throw new AmigaEmulationException("Host gateway token space exhausted.");
            }

            return token;
        }

        public void ResetExternalDevices(long cycle)
        {
            _ = cycle;
            _externalResetCount++;
            ResetCopperStartBootstrapSession();
            _pendingCiaInterrupts.Clear();
            _busAccesses.Clear();
            _cpuBusPhases.Clear();
            _lastCpuBusAccess = null;
            _lastCpuBusGrantedSlot = null;
            ResetChipDataBusLatch();
            ResetDeferredCpuBusBatchState(resetCounters: true);
            ClearChipSlots();
            _agnusLiveSlotKernel?.Reset();
            LiveAgnusDmaEnabled = _liveAgnusDmaDefault;
            ResetCiaAForHardwareReset();
            InvalidateInstructionFetchWindows();
            CiaB.Reset();
            Keyboard.Reset();
            _a1200PlatformIo?.Reset();
            UpdateCiaAPortAOutputSideEffects();
            Paula.Reset();
            Disk.Reset();
            _autoconfig.ResetConfiguration();
            _agnusRegisters.Reset();
            PublishAgnusRegisterState(0);
            Display.Reset();
            Agnus.Reset();
            Blitter.Reset();
            _agnusBusExecutor.Reset();
            _beamClock.Reset();
            _lineCycles = _beamClock.MaximumLineCycles;
            _nextVerticalBlankCycle = _beamClock.GetNextFrameStartCycle(0);
            _lastRasterAdvanceCycle = 0;
            ResetExternalResyncState();
            ResetHorizontalSyncCounter();
            _rasterlineScheduleCache.Reset();
            _hardwareScheduler.Reset();
            RebuildCpuBusBankTable();
        }

        public void MapReadOnlyMemory(uint baseAddress, ReadOnlySpan<byte> data)
        {
            MapMemory(baseAddress, data, readOnly: true);
        }

        public void MapWritableMemory(uint baseAddress, ReadOnlySpan<byte> data)
        {
            MapMemory(baseAddress, data, readOnly: false);
        }

        private void MapMemory(uint baseAddress, ReadOnlySpan<byte> data, bool readOnly)
        {
            if (data.IsEmpty)
            {
                throw new ArgumentException("Mapped memory cannot be empty.", nameof(data));
            }

            _mappedMemory.MapMemory(baseAddress, data, readOnly);
            InvalidateInstructionFetchWindows();
            RebuildCpuBusBankTable();
        }

        public byte ReadByte(uint address)
        {
            var value = ReadRawByte(address);
            if (TryGetCiaRegister(address, out var cia, out var ciaRegister) && cia == CiaA && ciaRegister == 0x0C)
            {
                Keyboard.AcknowledgeSerialDataRead(0);
            }

            return value;
        }

        byte IM68kBus.ReadByte(uint address, ref long cycle, M68kBusAccessKind accessKind)
            => ReadByte(address, ref cycle, ToAmigaBusAccessKind(accessKind));

        ushort IM68kBus.ReadWord(uint address, ref long cycle, M68kBusAccessKind accessKind)
            => ReadWord(address, ref cycle, ToAmigaBusAccessKind(accessKind));

        uint IM68kBus.ReadLong(uint address, ref long cycle, M68kBusAccessKind accessKind)
            => ReadLong(address, ref cycle, ToAmigaBusAccessKind(accessKind));

        void IM68kBus.WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind accessKind)
            => WriteByte(address, value, ref cycle, ToAmigaBusAccessKind(accessKind));

        void IM68kBus.WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind accessKind)
            => WriteWord(address, value, ref cycle, ToAmigaBusAccessKind(accessKind));

        void IM68kBus.WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind accessKind)
            => WriteLong(address, value, ref cycle, ToAmigaBusAccessKind(accessKind));

        bool IM68kCpuBusPhaseTrace.CpuBusPhaseTracingEnabled => _captureBusAccesses;

        bool IM68kInstructionRetirementTrace.InstructionRetirementTracingEnabled
            => _cpuInstructionRetirementObserver != null;

        void IM68kInstructionRetirementTrace.RecordInstructionRetirement(
            in M68kInstructionRetirementTrace trace)
            => _cpuInstructionRetirementObserver?.Invoke(trace);

        void IM68kCpuBusPhaseTrace.RecordCpuBusPhase(in M68kCpuBusPhase phase)
        {
            if (!_captureBusAccesses)
            {
                return;
            }

            var access = phase.AccessKind == M68kBusAccessKind.CpuInterruptAcknowledge
                ? null
                : _lastCpuBusAccess;
            var grantedSlot = phase.AccessKind == M68kBusAccessKind.CpuInterruptAcknowledge
                ? null
                : _lastCpuBusGrantedSlot;
            var secondWordCycle = access.HasValue ? GetSecondWordCycle(access.Value) : phase.CompletedCycle;
            var trace = new AmigaCpuBusPhaseTrace(
                phase,
                access,
                secondWordCycle,
                grantedSlot);
            _cpuBusPhases.Add(trace);
            _cpuBusPhaseObserver?.Invoke(trace);

            if (phase.AccessKind == M68kBusAccessKind.CpuInterruptAcknowledge)
            {
                _lastCpuBusAccess = null;
                _lastCpuBusGrantedSlot = null;
            }
        }

        bool IM68kPhysicalAddressMap.IsCpuPhysicalAddressMapped(uint address, int byteCount, M68kBusAccessKind accessKind)
            => IsCpuPhysicalAddressMapped(address, byteCount, ToAmigaBusAccessKind(accessKind));

        uint IM68kStablePhysicalAddressMap.CpuPhysicalAddressMapGeneration
            => _cpuPhysicalAddressMapGeneration;

        bool IM68kFastMemoryBus.TryReadFastByte(uint address, M68kBusAccessKind accessKind, out byte value)
        {
            if (!CanUseInterpreterFastRead(address, byteCount: 1, accessKind))
            {
                value = 0;
                return false;
            }

            value = accessKind == M68kBusAccessKind.CpuInstructionFetch
                ? ReadHostByte(address)
                : ReadRawByte(address);
            return true;
        }

        int IM68000BusCycleTiming.M68000BusCycleStartDelay
            => AgnusChipSlotScheduler.SlotCycles;

        bool IM68000BusCycleTiming.RequiresExactM68000PipelineFallback
            => _hardwareSpecializationEnabled;

        M68000BusAccessTiming IM68000BusCycleTiming.GetM68000BusAccessTiming(
            uint address,
            M68kOperandSize size,
            M68kBusAccessKind accessKind,
            bool isWrite,
            long requestedCycle,
            long completedCycle)
        {
            _ = isWrite;
            var target = accessKind == M68kBusAccessKind.CpuInstructionFetch
                ? ClassifyInstructionFetchTarget(address)
                : ClassifyTarget(address);
            var wordTransfers = size == M68kOperandSize.Long ? 2L : 1L;
            var nextBusCycle = ShouldUseChipSlotScheduler(target)
                ? completedCycle + AgnusChipSlotScheduler.SlotCycles
                : Math.Max(
                    requestedCycle + (wordTransfers * 4L),
                    completedCycle + (wordTransfers * 4L));
            return new M68000BusAccessTiming(completedCycle, nextBusCycle);
        }

        bool IM68kFastMemoryBus.TryReadFastWord(uint address, M68kBusAccessKind accessKind, out ushort value)
        {
            if (!CanUseInterpreterFastRead(address, byteCount: 2, accessKind))
            {
                value = 0;
                return false;
            }

            value = accessKind == M68kBusAccessKind.CpuInstructionFetch
                ? ReadHostWord(address)
                : ReadRawWord(address);
            return true;
        }

        bool IM68kFastMemoryBus.TryReadFastLong(uint address, M68kBusAccessKind accessKind, out uint value)
        {
            if (!CanUseInterpreterFastRead(address, byteCount: 4, accessKind))
            {
                value = 0;
                return false;
            }

            value = accessKind == M68kBusAccessKind.CpuInstructionFetch
                ? ReadHostLong(address)
                : ReadRawLong(address);
            return true;
        }

        bool IM68kFastMemoryBus.TryWriteFastByte(uint address, byte value, M68kBusAccessKind accessKind)
        {
            if (!CanUseInterpreterFastWrite(address, byteCount: 1))
            {
                return false;
            }

            WriteHostByte(address, value);
            return true;
        }

        bool IM68kFastMemoryBus.TryWriteFastWord(uint address, ushort value, M68kBusAccessKind accessKind)
        {
            if (!CanUseInterpreterFastWrite(address, byteCount: 2))
            {
                return false;
            }

            WriteHostWord(address, value);
            return true;
        }

        bool IM68kFastMemoryBus.TryWriteFastLong(uint address, uint value, M68kBusAccessKind accessKind)
        {
            if (!CanUseInterpreterFastWrite(address, byteCount: 4))
            {
                return false;
            }

            WriteHostLong(address, value);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanUseInterpreterFastRead(uint address, int byteCount, M68kBusAccessKind accessKind)
        {
            // The 68040 JIT max-speed profile explicitly treats CIA-A Port A as a host
            // device access. Keep this narrow so normal CIA timing remains observable.
            if (byteCount == 1 && (address & CpuAddressMask) == 0x00BF_E001u)
            {
                return true;
            }

            if (TryGetRealFastRamOffset(address, out var realFastOffset) &&
                realFastOffset + byteCount <= _realFastRam.Length)
            {
                return true;
            }

            var amigaAccessKind = ToAmigaBusAccessKind(accessKind);
            var target = amigaAccessKind == AmigaBusAccessKind.CpuInstructionFetch
                ? ClassifyInstructionFetchTarget(address)
                : ClassifyTarget(address);
            if (target is not (AmigaBusAccessTarget.Rom or AmigaBusAccessTarget.RealFastRam or AmigaBusAccessTarget.RtgVram))
            {
                return false;
            }

            var lastAddress = address + (uint)(byteCount - 1);
            var lastTarget = amigaAccessKind == AmigaBusAccessKind.CpuInstructionFetch
                ? ClassifyInstructionFetchTarget(lastAddress)
                : ClassifyTarget(lastAddress);
            return lastTarget == target;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CanUseInterpreterFastWrite(uint address, int byteCount)
        {
            if (byteCount == 1 && (address & CpuAddressMask) == 0x00BF_E001u)
            {
                return true;
            }

            if (TryGetRealFastRamOffset(address, out var realFastOffset) &&
                realFastOffset + byteCount <= _realFastRam.Length)
            {
                return true;
            }

            var target = ClassifyTarget(address);
            if (target is not (AmigaBusAccessTarget.RealFastRam or AmigaBusAccessTarget.RtgVram))
            {
                return false;
            }

            var lastAddress = address + (uint)(byteCount - 1);
            return ClassifyTarget(lastAddress) == target;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryReadExactCpuDataByte(uint address, ref long cycle, out byte value)
        {
            var normalizedAddress = address;
            if (TryGetCiaRegister(normalizedAddress, out var cia, out var ciaRegister) &&
                CanDeferExactCpuCiaRead(ciaRegister) &&
                TryDeferExactCpuCiaDataTiming(ref cycle))
            {
                value = ReadCiaRegisterValue(cia, ciaRegister, cycle);
                return true;
            }

            if (!TryResolveExactCpuDataRamRegion(
                normalizedAddress,
                1,
                out var region))
            {
                value = 0;
                return false;
            }

            AdvanceCpuAccessToCausalBusHorizon(region.Target, ref cycle);

            if (region.Target == AmigaBusAccessTarget.ExpansionRam &&
                TryDeferExactCpuExpansionDataTiming(AmigaBusAccessSize.Byte, ref cycle))
            {
                value = region.Memory[region.Offset];
                return true;
            }

            CommitExactCpuDataRamTiming(
                in region,
                AmigaBusAccessSize.Byte,
                ref cycle,
                isWrite: false,
                AmigaBusAccessKind.CpuDataRead,
                out var grantedCycle,
                out _);
            value = region.Memory[region.Offset];
            if (region.Target == AmigaBusAccessTarget.ChipRam)
            {
                RememberChipDataBusByte(value, grantedCycle, wasDma: false);
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryReadExactCpuDataWord(uint address, ref long cycle, out ushort value)
        {
            if (!TryResolveExactCpuDataRamRegion(
                address,
                2,
                out var region))
            {
                value = 0;
                return false;
            }

            AdvanceCpuAccessToCausalBusHorizon(region.Target, ref cycle);

            if (region.Target == AmigaBusAccessTarget.ExpansionRam &&
                TryDeferExactCpuExpansionDataTiming(AmigaBusAccessSize.Word, ref cycle))
            {
                value = (ushort)((region.Memory[region.Offset] << 8) | region.Memory[region.Offset + 1]);
                return true;
            }

            CommitExactCpuDataRamTiming(
                in region,
                AmigaBusAccessSize.Word,
                ref cycle,
                isWrite: false,
                AmigaBusAccessKind.CpuDataRead,
                out var grantedCycle,
                out _);
            value = (ushort)((region.Memory[region.Offset] << 8) | region.Memory[region.Offset + 1]);
            if (region.Target == AmigaBusAccessTarget.ChipRam)
            {
                RememberChipDataBusWord(value, grantedCycle, wasDma: false);
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryReadExactCpuDataLong(uint address, ref long cycle, out uint value)
        {
            if (!TryResolveExactCpuDataRamRegion(
                address,
                4,
                out var region))
            {
                value = 0;
                return false;
            }

            AdvanceCpuAccessToCausalBusHorizon(region.Target, ref cycle);

            if (region.Target == AmigaBusAccessTarget.ExpansionRam &&
                TryDeferExactCpuExpansionDataTiming(AmigaBusAccessSize.Long, ref cycle))
            {
                value = ((uint)region.Memory[region.Offset] << 24) |
                    ((uint)region.Memory[region.Offset + 1] << 16) |
                    ((uint)region.Memory[region.Offset + 2] << 8) |
                    region.Memory[region.Offset + 3];
                return true;
            }

            if (region.Target == AmigaBusAccessTarget.ChipRam)
            {
                CommitExactCpuDataRamTiming(
                    in region,
                    AmigaBusAccessSize.Long,
                    ref cycle,
                    isWrite: false,
                    AmigaBusAccessKind.CpuDataRead,
                    out var highCycle,
                    out var lowCycle);
                var high = region.Memory[region.Offset] << 8 |
                    region.Memory[region.Offset + 1];
                RememberChipDataBusWord((ushort)high, highCycle, wasDma: false);
                var lowRegion = GetSecondWordRegion(in region);
                var low = lowRegion.Memory[lowRegion.Offset] << 8 |
                    lowRegion.Memory[lowRegion.Offset + 1];
                RememberChipDataBusWord((ushort)low, lowCycle, wasDma: false);
                if (_useFastZeroWaitAccesses)
                {
                    cycle += AgnusChipSlotScheduler.SlotCycles;
                }
                Agnus.AdvanceTo(cycle);
                value = ((uint)high << 16) | (uint)low;
                return true;
            }

            CommitExactCpuDataRamTiming(
                in region,
                AmigaBusAccessSize.Long,
                ref cycle,
                isWrite: false,
                AmigaBusAccessKind.CpuDataRead,
                out var grantedCycle,
                out var secondWordCycle);
            value = ReadExactCpuDataRamLong(
                in region,
                grantedCycle,
                secondWordCycle);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint ReadExactCpuDataRamLong(
            in AmigaExactCpuDataRamRegion region,
            long firstWordCycle,
            long secondWordCycle)
        {
            return ((uint)region.Memory[region.Offset] << 24) |
                ((uint)region.Memory[region.Offset + 1] << 16) |
                ((uint)region.Memory[region.Offset + 2] << 8) |
                region.Memory[region.Offset + 3];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryWriteExactCpuDataByte(uint address, byte value, ref long cycle)
        {
            if (!TryResolveExactCpuDataRamRegion(
                address,
                1,
                out var region))
            {
                return false;
            }

            AdvanceCpuAccessToCausalBusHorizon(region.Target, ref cycle);

            if (region.Target == AmigaBusAccessTarget.ExpansionRam &&
                TryDeferExactCpuExpansionDataTiming(AmigaBusAccessSize.Byte, ref cycle))
            {
                WriteExactCpuDataByte(region, value, cycle);
                return true;
            }

            CommitExactCpuDataRamTiming(
                in region,
                AmigaBusAccessSize.Byte,
                ref cycle,
                isWrite: true,
                AmigaBusAccessKind.CpuDataWrite,
                OcsLiveDmaScratchCpuWrite.Byte(region.Target, region.Address, value),
                out var grantedCycle,
                out _);
            WriteExactCpuDataByte(region, value, grantedCycle);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryWriteExactCpuDataWord(uint address, ushort value, ref long cycle)
        {
            if (!TryResolveExactCpuDataRamRegion(
                address,
                2,
                out var region))
            {
                return false;
            }

            if (region.Target == AmigaBusAccessTarget.ChipRam &&
                TryJournalDeferredCpuChipWordWrite(address, value, ref cycle))
            {
                return true;
            }

            AdvanceCpuAccessToCausalBusHorizon(region.Target, ref cycle);

            if (region.Target == AmigaBusAccessTarget.ExpansionRam &&
                TryDeferExactCpuExpansionDataTiming(AmigaBusAccessSize.Word, ref cycle))
            {
                WriteExactCpuDataWord(region, value, cycle);
                return true;
            }

            CommitExactCpuDataRamTiming(
                in region,
                AmigaBusAccessSize.Word,
                ref cycle,
                isWrite: true,
                AmigaBusAccessKind.CpuDataWrite,
                OcsLiveDmaScratchCpuWrite.Word(region.Target, region.Address, value),
                out var grantedCycle,
                out _);
            WriteExactCpuDataWord(region, value, grantedCycle);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryWriteExactCpuDataLong(uint address, uint value, ref long cycle)
        {
            if (!TryResolveExactCpuDataRamRegion(
                address,
                4,
                out var region))
            {
                return false;
            }

            if (region.Target == AmigaBusAccessTarget.ChipRam &&
                TryJournalDeferredCpuChipLongWrite(address, value, ref cycle))
            {
                return true;
            }

            AdvanceCpuAccessToCausalBusHorizon(region.Target, ref cycle);

            if (region.Target == AmigaBusAccessTarget.ExpansionRam &&
                TryDeferExactCpuExpansionDataTiming(AmigaBusAccessSize.Long, ref cycle))
            {
                WriteExactCpuDataLong(region, value, cycle, cycle);
                return true;
            }

            if (region.Target == AmigaBusAccessTarget.ChipRam)
            {
                var high = (ushort)(value >> 16);
                CommitExactCpuDataRamTiming(
                    in region,
                    AmigaBusAccessSize.Long,
                    ref cycle,
                    isWrite: true,
                    AmigaBusAccessKind.CpuDataWrite,
                    OcsLiveDmaScratchCpuWrite.Long(region.Target, region.Address, value),
                    out var highCycle,
                    out var lowCycle);
                WriteExactCpuDataWord(region, high, highCycle);
                var lowRegion = GetSecondWordRegion(in region);
                var low = (ushort)value;
                WriteExactCpuDataWord(lowRegion, low, lowCycle);
                if (_useFastZeroWaitAccesses)
                {
                    cycle += AgnusChipSlotScheduler.SlotCycles;
                }
                Agnus.AdvanceTo(cycle);
                return true;
            }

            CommitExactCpuDataRamTiming(
                in region,
                AmigaBusAccessSize.Long,
                ref cycle,
                isWrite: true,
                AmigaBusAccessKind.CpuDataWrite,
                OcsLiveDmaScratchCpuWrite.Long(region.Target, region.Address, value),
                out var grantedCycle,
                out var secondWordCycle);
            WriteExactCpuDataLong(
                region,
                value,
                grantedCycle,
                secondWordCycle);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryResolveExactCpuDataRamRegion(
            uint address,
            int byteCount,
            out AmigaExactCpuDataRamRegion region)
        {
            var normalizedAddress = address;
            region = default;
            if (byteCount <= 0 ||
                normalizedAddress > CpuAddressMask ||
                (ulong)normalizedAddress + (ulong)byteCount > 0x0100_0000UL)
            {
                return false;
            }

            var lastAddress = normalizedAddress + (uint)(byteCount - 1);
            var bankIndex = (int)(normalizedAddress >> CpuBusBankShift);
            if (bankIndex != (int)(lastAddress >> CpuBusBankShift))
            {
                return false;
            }

            var offset = _cpuBusBankOffsets[bankIndex] + (int)(normalizedAddress & (CpuBusBankSize - 1));
            switch (_cpuBusBankKinds[bankIndex])
            {
                case CpuBusBankKind.ChipRam:
                    // Direct CPU data access cannot bypass the causal DMA executor:
                    // a previously eligible Copper/display/blitter transfer can change
                    // the next physical CPU grant even when the RAM bytes are contiguous.
                    if (LiveAgnusDmaEnabled)
                    {
                        return false;
                    }

                    if (offset < 0 || offset + byteCount > _chipRam.Length)
                    {
                        return false;
                    }

                    region = new AmigaExactCpuDataRamRegion(
                        AmigaMemoryBackendKind.ChipRam,
                        AmigaBusAccessTarget.ChipRam,
                        normalizedAddress,
                        _chipRam.Data,
                        offset);
                    return true;

                case CpuBusBankKind.ExpansionRam:
                    if (offset < 0 || offset + byteCount > _expansionRam.Length)
                    {
                        return false;
                    }

                    region = new AmigaExactCpuDataRamRegion(
                        AmigaMemoryBackendKind.ExpansionRam,
                        AmigaBusAccessTarget.ExpansionRam,
                        normalizedAddress,
                        _expansionRam.Data,
                        offset);
                    return true;

                case CpuBusBankKind.RealFastRam:
                    if (offset < 0 || offset + byteCount > _realFastRam.Length)
                    {
                        return false;
                    }

                    region = new AmigaExactCpuDataRamRegion(
                        AmigaMemoryBackendKind.RealFastRam,
                        AmigaBusAccessTarget.RealFastRam,
                        normalizedAddress,
                        _realFastRam.Data,
                        offset);
                    return true;
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool IM68kInstructionFetchWindowBus.TryGetInstructionFetchWindow(
            uint address,
            out M68kInstructionFetchWindow window)
            => TryGetInstructionFetchWindow(address, out window);

        void IM68kInstructionFetchWindowBus.CommitInstructionFetchWindowWord(
            in M68kInstructionFetchWindow window,
            uint address,
            ref long cycle,
            M68kInstructionFetchPublicationPhase publicationPhase,
            long retirementFloor,
            in M68kInstructionFetchPublicationContext publicationContext)
            => CommitInstructionFetchWindowWord(
                in window,
                address,
                ref cycle,
                publicationPhase,
                retirementFloor,
                in publicationContext);

        ushort IM68kInstructionFetchWindowBus.ReadInstructionFetchWindowWord(
            in M68kInstructionFetchWindow window,
            uint address,
            ref long cycle,
            M68kInstructionFetchPublicationPhase publicationPhase,
            long retirementFloor,
            in M68kInstructionFetchPublicationContext publicationContext)
            => ReadInstructionFetchWindowWord(
                in window,
                address,
                ref cycle,
                publicationPhase,
                retirementFloor,
                in publicationContext);

        bool IM68kFixedPlanRunBus.TryGetFixedPlanRunWindow(
            uint address,
            out M68kFixedPlanRunWindow window)
        {
            window = default;
			if (_captureBusAccesses ||
				!TryGetInstructionFetchWindow(address, out var fetchWindow))
            {
                return false;
            }

            var target = (AmigaBusAccessTarget)fetchWindow.BusTag;
            if (target != AmigaBusAccessTarget.Rom &&
                target != AmigaBusAccessTarget.RealFastRam &&
                target != AmigaBusAccessTarget.RtgVram)
            {
                return false;
            }

            window = new M68kFixedPlanRunWindow(
                in fetchWindow,
                readyCycleOffset: 0,
                nextBusCycleOffset: 4,
                deferredBatchEligible: true);
            return true;
        }

        internal bool TryWriteJournaledCpuCustomWord(
            uint address,
            ushort value,
            ref long cycle,
            AmigaBusAccessKind accessKind)
        {
            if (ClassifyTarget(address) != AmigaBusAccessTarget.CustomRegisters)
            {
                return false;
            }

            var requestedCycle = cycle;
            WriteCpuWordArbitrated(
                AmigaBusAccessTarget.CustomRegisters,
                address,
                value,
                ref cycle,
                accessKind,
                requestedCycle);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static AmigaExactCpuDataRamRegion GetSecondWordRegion(in AmigaExactCpuDataRamRegion region)
            => new AmigaExactCpuDataRamRegion(
                region.Kind,
                region.Target,
                region.Address + 2,
                region.Memory,
                region.Offset + 2);

        private static AmigaBusAccessKind ToAmigaBusAccessKind(M68kBusAccessKind accessKind)
            => accessKind switch
            {
                M68kBusAccessKind.CpuInstructionFetch => AmigaBusAccessKind.CpuInstructionFetch,
                M68kBusAccessKind.CpuDataWrite => AmigaBusAccessKind.CpuDataWrite,
                _ => AmigaBusAccessKind.CpuDataRead
            };

        internal bool TryGetInstructionFetchWindow(uint address, out M68kInstructionFetchWindow window)
        {
            window = default;
            if ((address & 1) != 0)
            {
                return false;
            }

            var endAddress = GetInstructionFetchPageEnd(address);
            if (!TrimInstructionFetchWindowForHostTrap(address, ref endAddress))
            {
                return false;
            }

            return TryGetRomOverlayInstructionFetchWindow(address, endAddress, out window) ||
                TryGetChipRamInstructionFetchWindow(address, endAddress, out window) ||
                TryGetLinearInstructionFetchWindow(
                    address,
                    endAddress,
                    _expansionRam.Data,
                    _expansionRam.BaseAddress,
                    AmigaBusAccessTarget.ExpansionRam,
                    out window) ||
                TryGetLinearInstructionFetchWindow(
                    address,
                    endAddress,
                    _realFastRam.Data,
                    _realFastRam.BaseAddress,
                    AmigaBusAccessTarget.RealFastRam,
                    out window) ||
                TryGetMappedRomInstructionFetchWindow(address, endAddress, out window);
        }

        internal uint InstructionFetchMappingGeneration => _instructionFetchWindowGeneration[0];

        internal bool IsChipRamInstructionFetchAddress(uint address)
            => (address & 1) == 0 && !IsRomOverlayAddress(address) && TryGetChipRamOffset(address, out _);

        internal ushort ReadCpuInstructionFetchChipWordSpeculative(uint address)
        {
            if (!IsChipRamInstructionFetchAddress(address))
            {
                throw new InvalidOperationException("CPU Chip instruction fetch is outside the current Chip RAM mapping.");
            }

            return ReadChipDmaWord(address);
        }

        internal ushort ReadCpuInstructionFetchChipWordAtGrantedSlot(uint address, long grantedCycle)
        {
            RejectCommittedChipAccessBehindHorizon(grantedCycle);
            var value = ReadCpuInstructionFetchChipWordSpeculative(address);
            RememberChipDataBusWord(value, grantedCycle, wasDma: false,
                AmigaBusRequester.Cpu, AmigaBusAccessKind.CpuInstructionFetch);
            return value;
        }

        internal void CommitInstructionFetchWindowWord(
            in M68kInstructionFetchWindow window,
            uint address,
            ref long cycle,
            M68kInstructionFetchPublicationPhase publicationPhase = M68kInstructionFetchPublicationPhase.Required,
            long retirementFloor = long.MinValue,
            in M68kInstructionFetchPublicationContext publicationContext = default)
            => _ = ReadInstructionFetchWindowWord(
                in window,
                address,
                ref cycle,
                publicationPhase,
                retirementFloor,
                in publicationContext);

        internal ushort ReadInstructionFetchWindowWord(
            in M68kInstructionFetchWindow window,
            uint address,
            ref long cycle,
            M68kInstructionFetchPublicationPhase publicationPhase = M68kInstructionFetchPublicationPhase.Required,
            long retirementFloor = long.MinValue,
            in M68kInstructionFetchPublicationContext publicationContext = default)
        {
            _lastDeferredCpuInstructionFetchTimingToken = 0;
            var target = (AmigaBusAccessTarget)window.BusTag;
            var scalarChipFetchProof = default(CpuChipFetchWordRequest);
            var scalarChipFetchShadowPublishedHorizon = ExecutedChipBusHorizon;
            var scalarChipFetchShadowExecutorHorizon = _agnusBusExecutor.ExecutedThroughCycle;
            var scalarChipFetchShadowSlotContendedClean =
                _hardwareScheduler.IsSlotContendedCleanThrough(cycle);
            var hasScalarChipFetchShadow = target == AmigaBusAccessTarget.ChipRam &&
                TryPredictScalarCpuChipInstructionFetch(address, cycle, out scalarChipFetchProof);
            if (target == AmigaBusAccessTarget.ChipRam &&
                publicationPhase == M68kInstructionFetchPublicationPhase.InterruptibleBranchTarget)
            {
                var interruptibleRequestedCycle = cycle;
                var result = AdvanceInterruptibleCpuInstructionFetch(
                    target,
                    address,
                    ref cycle,
                    (publicationContext.StatusRegister >> 8) & 0x07,
                    out var interruptibleGrantedCycle);
                if (result == CpuWaitGrantAdvanceResult.InterruptBoundary)
                {
                    var pendingBranchControlCycles =
                        GetPendingInterruptedBranchControlCycles(
                            in publicationContext,
                            cycle,
                            LineCycles);
                    throw new M68kInstructionFetchInterruptedException(
                        cycle,
                        interruptibleRequestedCycle,
                        in publicationContext,
                        pendingBranchControlCycles: pendingBranchControlCycles);
                }

                if (result is CpuWaitGrantAdvanceResult.Granted or
                    CpuWaitGrantAdvanceResult.CommittedBranchTargetAtInterruptBoundary)
                {
                    CaptureExactCpuAccess(
                        AmigaBusAccessKind.CpuInstructionFetch,
                        AmigaBusAccessTarget.ChipRam,
                        address,
                        AmigaBusAccessSize.Word,
                        interruptibleRequestedCycle,
                        isWrite: false,
                        interruptibleGrantedCycle,
                        cycle);
                    var value = ReadCpuInstructionFetchChipWordAtGrantedSlot(
                        address,
                        interruptibleGrantedCycle);
                    if (result ==
                        CpuWaitGrantAdvanceResult.CommittedBranchTargetAtInterruptBoundary)
                    {
                        _committedBranchInterruptTailPending = true;
                        _committedBranchInterruptRequestedCycle =
                            interruptibleRequestedCycle;
                        _committedBranchInterruptPublicationContext =
                            publicationContext;
                    }

                    return value;
                }
            }
            if (target == AmigaBusAccessTarget.ChipRam &&
                publicationPhase == M68kInstructionFetchPublicationPhase.CancellableSuccessor &&
                _committedBranchInterruptTailPending)
            {
                var successorRequestedCycle = cycle;
                var result = AdvanceBranchSuccessorCpuInstructionFetch(
                    target,
                    address,
                    ref cycle,
                    out var successorGrantedCycle);
                if (result == CpuWaitGrantAdvanceResult.Granted)
                {
                    CaptureExactCpuAccess(
                        AmigaBusAccessKind.CpuInstructionFetch,
                        AmigaBusAccessTarget.ChipRam,
                        address,
                        AmigaBusAccessSize.Word,
                        successorRequestedCycle,
                        isWrite: false,
                        successorGrantedCycle,
                        cycle);
                    _ = ReadCpuInstructionFetchChipWordAtGrantedSlot(
                        address,
                        successorGrantedCycle);
                    var interruptedRequestedCycle =
                        _committedBranchInterruptRequestedCycle;
                    var interruptedPublicationContext =
                        _committedBranchInterruptPublicationContext;
                    _committedBranchInterruptTailPending = false;
                    throw new M68kInstructionFetchInterruptedException(
                        cycle,
                        interruptedRequestedCycle,
                        in interruptedPublicationContext,
                        retainedCommittedTargetPair: true);
                }
            }
            if (target == AmigaBusAccessTarget.ChipRam &&
                publicationPhase is
                    M68kInstructionFetchPublicationPhase.CommittedDisplacedDbccTargetHead or
                    M68kInstructionFetchPublicationPhase.CommittedDisplacedDbccTargetTail)
            {
                // Commitment freezes the completion of the slot that normal
                // arbitration grants. It does not permit either word of the
                // pair to relocate an already-scheduled refresh transfer.
                CommitExactCpuDataTiming(
                    target,
                    address,
                    AmigaBusAccessSize.Word,
                    ref cycle,
                    isWrite: false,
                    AmigaBusAccessKind.CpuInstructionFetch,
                    out _,
                    out _);

                return window.ReadWord(address);
            }
            if (target == AmigaBusAccessTarget.ChipRam &&
                publicationPhase == M68kInstructionFetchPublicationPhase.CommittedBranchTargetTail)
            {
                // A committed fetch cannot be cancelled once granted, but it
                // does not outrank a refresh slot that is already present on
                // the physical Agnus timeline. Submit it through the ordinary
                // exact arbiter and retain the resulting frozen completion.
                CommitExactCpuDataTiming(
                    target,
                    address,
                    AmigaBusAccessSize.Word,
                    ref cycle,
                    isWrite: false,
                    AmigaBusAccessKind.CpuInstructionFetch,
                    out _,
                    out _);

                return window.ReadWord(address);
            }
            if (target == AmigaBusAccessTarget.ChipRam &&
                publicationPhase == M68kInstructionFetchPublicationPhase.CommittedMemoryWritebackSuccessor)
            {
                // Writeback makes this successor non-cancellable, but its
                // physical transfer still waits behind existing DMA owners.
                CommitExactCpuDataTiming(
                    target,
                    address,
                    AmigaBusAccessSize.Word,
                    ref cycle,
                    isWrite: false,
                    AmigaBusAccessKind.CpuInstructionFetch,
                    out _,
                    out _);

                return window.ReadWord(address);
            }
            if (target == AmigaBusAccessTarget.ChipRam &&
                publicationPhase == M68kInstructionFetchPublicationPhase.CancellableSuccessor &&
                (publicationContext.PendingInternalCycles > 0 ||
                    Paula.GetHighestCpuVisibleInterruptLevel(cycle) >
                        ((publicationContext.StatusRegister >> 8) & 0x07)))
            {
                // A taken Bcc publishes its successor from the live branch
                // transition. Preserve a DMA word that has already started,
                // but do not let scheduler look-ahead turn later Copper words
                // into an indivisible reservation. The successor remains
                // cancellable until this ordinary arbitration grants it.
                var successorRequestedCycle = cycle;
                var result = AdvanceBranchSuccessorCpuInstructionFetch(
                    target,
                    address,
                    ref cycle,
                    out var successorGrantedCycle);
                if (result == CpuWaitGrantAdvanceResult.Granted)
                {
                    CaptureExactCpuAccess(
                        AmigaBusAccessKind.CpuInstructionFetch,
                        AmigaBusAccessTarget.ChipRam,
                        address,
                        AmigaBusAccessSize.Word,
                        successorRequestedCycle,
                        isWrite: false,
                        successorGrantedCycle,
                        cycle);
                    return ReadCpuInstructionFetchChipWordAtGrantedSlot(
                        address,
                    successorGrantedCycle);
                }
            }
            if (target == AmigaBusAccessTarget.ChipRam &&
                TryDeferCpuChipInstructionFetch(
                    address,
                    ref cycle,
                    publicationPhase,
                    retirementFloor,
                    in publicationContext,
                    out var deferredValue))
            {
                return deferredValue;
            }
            if (target == AmigaBusAccessTarget.ChipRam && _deferredCpuBusBatchActive)
            {
                // A Chip fetch may only execute inside the deferred batch after
                // an executor lease has proven its exact grant and value. Do not
                // let the scalar fallback inherit a speculative CPU timeline.
                // Synchronize the proven prefix first, then end the batch before
                // exposing this unproven word through the ordinary causal path.
                FlushDeferredCpuDataTiming(ref cycle);
            }
            if (target is AmigaBusAccessTarget.ExpansionRam or AmigaBusAccessTarget.Rom &&
                TryDeferExactCpuExpansionDataTiming(
                    AmigaBusAccessSize.Word,
                    ref cycle,
                    AmigaBusAccessKind.CpuInstructionFetch,
                    target,
                    publicationPhase,
                    retirementFloor,
                    in publicationContext))
            {
                return window.ReadWord(address);
            }

            CommitExactCpuDataTiming(
                target,
                address,
                AmigaBusAccessSize.Word,
                ref cycle,
                isWrite: false,
                AmigaBusAccessKind.CpuInstructionFetch,
                out var grantedCycle,
                out _);
            var scalarValue = window.ReadWord(address);
            if (hasScalarChipFetchShadow)
            {
                CompareScalarCpuChipInstructionFetchShadow(
                    in scalarChipFetchProof,
                    grantedCycle,
                    scalarValue,
                    scalarChipFetchShadowPublishedHorizon,
                    scalarChipFetchShadowExecutorHorizon,
                    scalarChipFetchShadowSlotContendedClean);
            }
            return scalarValue;
        }

        private static uint GetInstructionFetchPageEnd(uint address)
        {
            var end = (address & ~(uint)(InstructionFetchWindowMaxBytes - 1)) + InstructionFetchWindowMaxBytes;
            return end == 0 || end > 0x0100_0000u ? 0x0100_0000u : end;
        }

        private bool TryGetRomOverlayInstructionFetchWindow(
            uint address,
            uint endAddress,
            out M68kInstructionFetchWindow window)
        {
            window = default;
            if (!_mappedMemory.TryGetRomOverlayInstructionFetchMemory(
                address,
                endAddress,
                _romOverlayEnabled,
                out var memory,
                out var offset,
                out var windowEnd))
            {
                return false;
            }

            return TryCreateInstructionFetchWindow(
                memory,
                offset,
                address,
                windowEnd,
                AmigaBusAccessTarget.Rom,
                out window);
        }

        private bool TryGetChipRamInstructionFetchWindow(
            uint address,
            uint endAddress,
            out M68kInstructionFetchWindow window)
        {
            window = default;
            if (IsRomOverlayAddress(address) ||
                !TryGetChipRamOffset(address, out var offset))
            {
                return false;
            }

            var contiguousEnd = address + (uint)(_chipRam.Length - offset);
            var decodeEnd = Math.Min(endAddress, _chipRam.DecodeSize);
            return TryCreateInstructionFetchWindow(
                _chipRam.Data,
                offset,
                address,
                Math.Min(decodeEnd, contiguousEnd),
                AmigaBusAccessTarget.ChipRam,
                out window);
        }

        private bool TryGetLinearInstructionFetchWindow(
            uint address,
            uint endAddress,
            byte[] memory,
            uint baseAddress,
            AmigaBusAccessTarget target,
            out M68kInstructionFetchWindow window)
        {
            window = default;
            if (memory.Length == 0 || address < baseAddress)
            {
                return false;
            }

            var relative = address - baseAddress;
            if (relative >= memory.Length)
            {
                return false;
            }

            var memoryOffset = checked((int)relative);
            var contiguousEnd = address + (uint)(memory.Length - memoryOffset);
            return TryCreateInstructionFetchWindow(
                memory,
                memoryOffset,
                address,
                Math.Min(endAddress, contiguousEnd),
                target,
                out window);
        }

        private bool TryGetMappedRomInstructionFetchWindow(
            uint address,
            uint endAddress,
            out M68kInstructionFetchWindow window)
        {
            window = default;
            if (!_mappedMemory.TryGetMappedRomInstructionFetchMemory(
                address,
                endAddress,
                out var memory,
                out var offset,
                out var windowEnd))
            {
                return false;
            }

            return TryCreateInstructionFetchWindow(
                memory,
                offset,
                address,
                windowEnd,
                AmigaBusAccessTarget.Rom,
                out window);
        }

        private bool TryCreateInstructionFetchWindow(
            byte[] memory,
            int memoryOffset,
            uint address,
            uint endAddress,
            AmigaBusAccessTarget target,
            out M68kInstructionFetchWindow window)
        {
            window = default;
            if ((ulong)address + 1u >= endAddress)
            {
                return false;
            }

            window = new M68kInstructionFetchWindow(
                memory,
                memoryOffset,
                address,
                endAddress,
                CpuAddressMask,
                (int)target,
                _instructionFetchWindowGeneration,
                _instructionFetchWindowGeneration[0]);
            return true;
        }

        private bool TrimInstructionFetchWindowForHostTrap(uint startAddress, ref uint endAddress)
        {
            if (!HostTrapStubPageHasTrap(startAddress))
            {
                return true;
            }

            var index = _hostTrapStubAddresses.BinarySearch(startAddress);
            if (index >= 0)
            {
                return false;
            }

            index = ~index;
            if (index > 0)
            {
                var previousTrapAddress = _hostTrapStubAddresses[index - 1];
                if (startAddress < previousTrapAddress + HostGatewayInstructionLength)
                {
                    return false;
                }
            }

            if (index < _hostTrapStubAddresses.Count)
            {
                var nextTrapAddress = _hostTrapStubAddresses[index];
                if (nextTrapAddress < endAddress)
                {
                    endAddress = nextTrapAddress;
                }
            }

            return true;
        }

        public byte ReadByte(uint address, ref long cycle, AmigaBusAccessKind accessKind)
        {
            return ReadByte(address, ref cycle, accessKind, sampleCustomAtGrantedCycle: true);
        }

        private byte ReadByte(
            uint address,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            bool sampleCustomAtGrantedCycle)
        {
            if (IsCustomRegisterByteAddress(address))
            {
                FlushDeferredCpuDataTiming(ref cycle);
                AdvanceCpuAccessToCausalBusHorizon(AmigaBusAccessTarget.CustomRegisters, ref cycle);
                return ReadCpuCustomByte(address, ref cycle, accessKind, sampleCustomAtGrantedCycle);
            }

            if (TryGetCiaRegister(address, out var directCia, out var directCiaRegister))
            {
                FlushDeferredCpuDataTiming(ref cycle);
                return ReadCpuCiaByte(address, directCia, directCiaRegister, ref cycle, accessKind);
            }

            var target = ClassifyTarget(address);
            FlushDeferredCpuDataTimingForAccess(
                target,
                AmigaBusAccessSize.Byte,
                accessKind,
                isWrite: false,
                ref cycle);
        RetryCausalGrant:
            if (_useFastZeroWaitAccesses)
            {
                var requestedCycle = cycle;
                GrantFastCpuAccessCycles(
                    target,
                    address,
                    AmigaBusAccessSize.Byte,
                    cycle,
                    accessKind,
                    isWrite: false,
                    out var grantedCycle,
                    out _,
                out var completedCycle);
                AdvanceDmaAfterCpuGrantIfNeeded(target, address, requestedCycle, grantedCycle, isWrite: false);
                if (IsCpuChipBusGrantOvertaken(target, grantedCycle))
                {
                    AdvanceCpuAccessToCausalBusHorizon(target, ref cycle);
                    goto RetryCausalGrant;
                }

                var fastValue = sampleCustomAtGrantedCycle && target == AmigaBusAccessTarget.CustomRegisters
                    ? ReadRawByte(address, grantedCycle)
                    : ReadRawByte(address);
                if (target == AmigaBusAccessTarget.ChipRam)
                {
                    RememberChipDataBusByte(fastValue, grantedCycle, wasDma: false);
                }

                cycle = completedCycle;
                if (TryGetCiaRegister(address, out var fastCia, out var fastCiaRegister) && fastCia == CiaA && fastCiaRegister == 0x0C)
                {
                    Keyboard.AcknowledgeSerialDataRead(cycle);
                }

                return fastValue;
            }

            var arbitrationRequestedCycle = cycle;
            var access = Arbitrate(AmigaBusRequester.Cpu, accessKind, target, address, AmigaBusAccessSize.Byte, arbitrationRequestedCycle, isWrite: false);
            AdvanceDmaAfterCpuGrantIfNeeded(target, address, arbitrationRequestedCycle, access.GrantedCycle, isWrite: false);
            if (IsCpuChipBusGrantOvertaken(target, access.GrantedCycle))
            {
                AdvanceCpuAccessToCausalBusHorizon(target, ref cycle);
                goto RetryCausalGrant;
            }

            var value = sampleCustomAtGrantedCycle && target == AmigaBusAccessTarget.CustomRegisters
                ? ReadRawByte(address, access.GrantedCycle)
                : ReadRawByte(address);
            if (target == AmigaBusAccessTarget.ChipRam)
            {
                RememberChipDataBusByte(value, access.GrantedCycle, wasDma: false);
            }

            cycle = access.CompletedCycle;
            if (TryGetCiaRegister(address, out var cia, out var ciaRegister) && cia == CiaA && ciaRegister == 0x0C)
            {
                Keyboard.AcknowledgeSerialDataRead(cycle);
            }

            return value;
        }

        private byte ReadCpuCiaByte(
            uint address,
            AmigaCia cia,
            int ciaRegister,
            ref long cycle,
            AmigaBusAccessKind accessKind)
        {
            long sampleCycle;
            long completedCycle;
            if (_useFastZeroWaitAccesses)
            {
                GrantFastCpuAccessCycles(
                    AmigaBusAccessTarget.Cia,
                    address,
                    AmigaBusAccessSize.Byte,
                    cycle,
                    accessKind,
                    isWrite: false,
                    out sampleCycle,
                    out _,
                    out completedCycle);
            }
            else
            {
                var access = Arbitrate(
                    AmigaBusRequester.Cpu,
                    accessKind,
                    AmigaBusAccessTarget.Cia,
                    address,
                    AmigaBusAccessSize.Byte,
                    cycle,
                    isWrite: false);
                sampleCycle = access.GrantedCycle;
                completedCycle = access.CompletedCycle;
            }

            if (ciaRegister is >= 0x04 and <= 0x07)
            {
                // CIA timer counters are driven by E-clock. A counter read is
                // a CPU-visible grant boundary, so materialize decrements
                // through the sampled bus cycle before returning the value.
                AdvanceCiaTimersTo(sampleCycle);
            }

            var value = ReadCiaRegisterValue(cia, ciaRegister, sampleCycle);
            cycle = completedCycle;
            if (cia == CiaA && ciaRegister == 0x0C)
            {
                Keyboard.AcknowledgeSerialDataRead(cycle);
            }

            return value;
        }

        private byte ReadCpuCustomByte(
            uint address,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            bool sampleCustomAtGrantedCycle)
        {
            var originalRequestedCycle = cycle;
        RetryCausalGrant:
            var requestedCycle = cycle;
            long grantedCycle;
            long completedCycle;
            if (_useFastZeroWaitAccesses)
            {
                GrantFastCpuAccessCycles(
                    AmigaBusAccessTarget.CustomRegisters,
                    address,
                    AmigaBusAccessSize.Byte,
                    cycle,
                    accessKind,
                    isWrite: false,
                    out grantedCycle,
                    out _,
                    out completedCycle);
            }
            else
            {
                var access = Arbitrate(AmigaBusRequester.Cpu, accessKind, AmigaBusAccessTarget.CustomRegisters, address, AmigaBusAccessSize.Byte, cycle, isWrite: false);
                grantedCycle = access.GrantedCycle;
                completedCycle = access.CompletedCycle;
            }

            AdvanceDmaAfterCpuGrantIfNeeded(AmigaBusAccessTarget.CustomRegisters, address, requestedCycle, grantedCycle, isWrite: false);
            if (IsCpuChipBusGrantOvertaken(AmigaBusAccessTarget.CustomRegisters, grantedCycle))
            {
                AdvanceCpuAccessToCausalBusHorizon(AmigaBusAccessTarget.CustomRegisters, ref cycle);
                goto RetryCausalGrant;
            }

            var sampleCycle = sampleCustomAtGrantedCycle ? grantedCycle : long.MinValue;
            var value = ReadCpuCustomByteAtGranted(
                (ushort)(address - 0x00DFF000),
                grantedCycle,
                sampleCycle);
            RecordCpuCustomRegisterRead(
                address,
                value,
                originalRequestedCycle,
                grantedCycle,
                completedCycle,
                sampleCycle,
                accessKind);
            cycle = completedCycle;
            return value;
        }

        private ushort ReadCpuCustomWord(
            uint address,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            bool sampleCustomAtGrantedCycle)
        {
            var originalRequestedCycle = cycle;
        RetryCausalGrant:
            var requestedCycle = cycle;
            long grantedCycle;
            long completedCycle;
            if (_useFastZeroWaitAccesses)
            {
                GrantFastCpuAccessCycles(
                    AmigaBusAccessTarget.CustomRegisters,
                    address,
                    AmigaBusAccessSize.Word,
                    cycle,
                    accessKind,
                    isWrite: false,
                    out grantedCycle,
                    out _,
                    out completedCycle);
            }
            else
            {
                var access = Arbitrate(AmigaBusRequester.Cpu, accessKind, AmigaBusAccessTarget.CustomRegisters, address, AmigaBusAccessSize.Word, cycle, isWrite: false);
                grantedCycle = access.GrantedCycle;
                completedCycle = access.CompletedCycle;
            }

            AdvanceDmaAfterCpuGrantIfNeeded(AmigaBusAccessTarget.CustomRegisters, address, requestedCycle, grantedCycle, isWrite: false);
            if (IsCpuChipBusGrantOvertaken(AmigaBusAccessTarget.CustomRegisters, grantedCycle))
            {
                AdvanceCpuAccessToCausalBusHorizon(AmigaBusAccessTarget.CustomRegisters, ref cycle);
                goto RetryCausalGrant;
            }

            var sampleCycle = sampleCustomAtGrantedCycle ? grantedCycle : long.MinValue;
            var value = ReadCpuCustomWordAtGranted(
                (ushort)(address - 0x00DFF000),
                grantedCycle,
                sampleCycle);
            RecordCpuCustomRegisterRead(address, value, originalRequestedCycle, grantedCycle, completedCycle, sampleCycle, accessKind);
            cycle = completedCycle;
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RecordCpuCustomRegisterRead(
            uint address,
            ushort value,
            long requestedCycle,
            long grantedCycle,
            long completedCycle,
            long sampleCycle,
            AmigaBusAccessKind accessKind)
        {
            var trace = _customRegisterReadTrace;
            if (!_captureBusAccesses && trace == null)
            {
                return;
            }

            var offset = (ushort)(address & 0x01FE);
            var read = new CustomRegisterRead(
                offset,
                value,
                requestedCycle,
                grantedCycle,
                completedCycle,
                sampleCycle,
                accessKind);
            if (_captureBusAccesses)
            {
                _customRegisterReads.Add(read);
            }

            if (trace != null &&
                offset >= _customRegisterReadTraceStart &&
                offset < _customRegisterReadTraceEndExclusive)
            {
                trace.Add(read);
            }
        }

        private uint ReadCpuCustomLong(
            uint address,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            bool sampleCustomAtGrantedCycle)
        {
            // A 68000 longword is two independently arbitrated word transfers.
            // Execute the first half before selecting the second slot so DMA
            // caused by that read can run between them without leaving a
            // precomputed CPU grant behind the executed bus horizon.
            cycle += AgnusChipSlotScheduler.SlotCycles;
            AdvanceCpuAccessToCausalBusHorizon(AmigaBusAccessTarget.CustomRegisters, ref cycle);
            var high = ReadCpuCustomWord(
                address,
                ref cycle,
                accessKind,
                sampleCustomAtGrantedCycle);

            cycle += AgnusChipSlotScheduler.SlotCycles;
            AdvanceCpuAccessToCausalBusHorizon(AmigaBusAccessTarget.CustomRegisters, ref cycle);

            var lowAddress = address + 2;
            var low = IsCustomRegisterWordAddress(lowAddress)
                ? ReadCpuCustomWord(
                    lowAddress,
                    ref cycle,
                    accessKind,
                    sampleCustomAtGrantedCycle)
                : ReadWord(
                    lowAddress,
                    ref cycle,
                    accessKind,
                    sampleCustomAtGrantedCycle);
            Agnus.AdvanceTo(cycle);
            return ((uint)high << 16) | low;
        }

        public void WriteByte(uint address, byte value, long cycle)
        {
            WriteByte(address, value, ref cycle, AmigaBusAccessKind.CpuDataWrite);
        }

        public void WriteByte(uint address, byte value, ref long cycle, AmigaBusAccessKind accessKind)
        {
            var target = ClassifyTarget(address);
            var requestedCycle = cycle;
            FlushDeferredCpuDataTimingForAccess(
                target,
                AmigaBusAccessSize.Byte,
                accessKind,
                isWrite: true,
                ref cycle);
            if (_useFastZeroWaitAccesses)
            {
                WriteCpuByteFast(target, address, value, ref cycle, accessKind, requestedCycle);
                return;
            }

            WriteCpuByteArbitrated(target, address, value, ref cycle, accessKind, requestedCycle);
        }

        internal void WriteTasCpuDataByte(uint address, byte value, ref long cycle)
        {
            var target = ClassifyTarget(address);
            var requestedCycle = cycle;
            FlushDeferredCpuDataTimingForAccess(
                target,
                AmigaBusAccessSize.Byte,
                AmigaBusAccessKind.CpuDataWrite,
                isWrite: true,
                ref cycle);
            if (_useFastZeroWaitAccesses)
            {
                GrantFastCpuAccessCycles(
                    target,
                    address,
                    AmigaBusAccessSize.Byte,
                    cycle,
                    AmigaBusAccessKind.CpuDataWrite,
                    isWrite: true,
                    out var grantedCycle,
                    out _,
                    out var completedCycle);
                AdvanceDmaAfterCpuGrantIfNeeded(target, address, requestedCycle, grantedCycle, isWrite: true);
                if (target != AmigaBusAccessTarget.ChipRam)
                {
                    WriteRawByte(address, value, grantedCycle, default(CpuWritePolicy));
                }

                cycle = completedCycle;
                return;
            }

            var access = Arbitrate(AmigaBusRequester.Cpu, AmigaBusAccessKind.CpuDataWrite, target, address, AmigaBusAccessSize.Byte, cycle, isWrite: true);
            AdvanceDmaAfterCpuGrantIfNeeded(target, address, requestedCycle, access.GrantedCycle, isWrite: true);
            if (target != AmigaBusAccessTarget.ChipRam)
            {
                WriteRawByte(address, value, access.GrantedCycle, default(CpuWritePolicy));
            }

            cycle = access.CompletedCycle;
        }

        public void WriteWord(uint address, ushort value, long cycle)
        {
            WriteWord(address, value, ref cycle, AmigaBusAccessKind.CpuDataWrite);
        }

        public void WriteWord(uint address, ushort value, ref long cycle, AmigaBusAccessKind accessKind)
        {
            var target = ClassifyTarget(address);
            if (_deferredCpuBusBatchActive &&
                !_agnusBusExecutor.IsFlushingCpuEventJournal &&
                target == AmigaBusAccessTarget.ChipRam &&
                accessKind == AmigaBusAccessKind.CpuDataWrite)
            {
                if (TryJournalDeferredCpuChipWordWrite(address, value, ref cycle))
                {
                    return;
                }
            }

            if (_deferredCpuBusBatchActive &&
                !_agnusBusExecutor.IsFlushingCpuEventJournal &&
                target == AmigaBusAccessTarget.CustomRegisters &&
                accessKind == AmigaBusAccessKind.CpuDataWrite &&
                TryJournalDeferredCpuCustomWordWrite(address, value, ref cycle))
            {
                return;
            }

            var requestedCycle = cycle;
            FlushDeferredCpuDataTimingForAccess(
                target,
                AmigaBusAccessSize.Word,
                accessKind,
                isWrite: true,
                ref cycle);
            if (_useFastZeroWaitAccesses)
            {
                WriteCpuWordFast(target, address, value, ref cycle, accessKind, requestedCycle);
                return;
            }

            WriteCpuWordArbitrated(target, address, value, ref cycle, accessKind, requestedCycle);
        }

        public ushort ReadWord(uint address)
        {
            return ReadHostWord(address);
        }

        public ushort ReadWord(uint address, ref long cycle, AmigaBusAccessKind accessKind)
        {
            return ReadWord(address, ref cycle, accessKind, sampleCustomAtGrantedCycle: true);
        }

        private ushort ReadWord(
            uint address,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            bool sampleCustomAtGrantedCycle)
        {
            if (IsCustomRegisterWordAddress(address))
            {
                FlushDeferredCpuDataTiming(ref cycle);
                AdvanceCpuAccessToCausalBusHorizon(AmigaBusAccessTarget.CustomRegisters, ref cycle);
                return ReadCpuCustomWord(address, ref cycle, accessKind, sampleCustomAtGrantedCycle);
            }

            var target = accessKind == AmigaBusAccessKind.CpuInstructionFetch
                ? ClassifyInstructionFetchTarget(address)
                : ClassifyTarget(address);
            FlushDeferredCpuDataTimingForAccess(
                target,
                AmigaBusAccessSize.Word,
                accessKind,
                isWrite: false,
                ref cycle);
            if (accessKind == AmigaBusAccessKind.CpuInstructionFetch &&
                (target == AmigaBusAccessTarget.ChipRam ||
                    target == AmigaBusAccessTarget.ExpansionRam))
            {
                CommitExactCpuDataTiming(
                    target,
                    address,
                    AmigaBusAccessSize.Word,
                    ref cycle,
                    isWrite: false,
                    accessKind,
                    out var grantedCycle,
                    out _);
                return ReadCpuWordValue(target, address, grantedCycle, accessKind, sampleCustomAtGrantedCycle);
            }

        RetryCausalGrant:
            if (_useFastZeroWaitAccesses)
            {
                var requestedCycle = cycle;
                GrantFastCpuAccessCycles(
                    target,
                    address,
                    AmigaBusAccessSize.Word,
                    cycle,
                    accessKind,
                    isWrite: false,
                    out var grantedCycle,
                    out _,
                out var completedCycle);
                AdvanceDmaAfterCpuGrantIfNeeded(target, address, requestedCycle, grantedCycle, isWrite: false);
                if (IsCpuChipBusGrantOvertaken(target, grantedCycle))
                {
                    AdvanceCpuAccessToCausalBusHorizon(target, ref cycle);
                    goto RetryCausalGrant;
                }

                var fastValue = ReadCpuWordValue(target, address, grantedCycle, accessKind, sampleCustomAtGrantedCycle);
                cycle = completedCycle;
                return fastValue;
            }

            var arbitrationRequestedCycle = cycle;
            var access = Arbitrate(AmigaBusRequester.Cpu, accessKind, target, address, AmigaBusAccessSize.Word, arbitrationRequestedCycle, isWrite: false);
            AdvanceDmaAfterCpuGrantIfNeeded(target, address, arbitrationRequestedCycle, access.GrantedCycle, isWrite: false);
            if (IsCpuChipBusGrantOvertaken(target, access.GrantedCycle))
            {
                AdvanceCpuAccessToCausalBusHorizon(target, ref cycle);
                goto RetryCausalGrant;
            }

            var value = ReadCpuWordValue(target, address, access.GrantedCycle, accessKind, sampleCustomAtGrantedCycle);
            cycle = access.CompletedCycle;
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort ReadCpuWordValue(
            AmigaBusAccessTarget target,
            uint address,
            long grantedCycle,
            AmigaBusAccessKind accessKind,
            bool sampleCustomAtGrantedCycle)
        {
            if (target == AmigaBusAccessTarget.HostTrap &&
                accessKind == AmigaBusAccessKind.CpuInstructionFetch)
            {
                return ReadHostWord(address);
            }

            var value = sampleCustomAtGrantedCycle && target == AmigaBusAccessTarget.CustomRegisters
                ? ReadRawWord(address, grantedCycle)
                : ReadRawWord(address);
            if (target == AmigaBusAccessTarget.ChipRam)
            {
                RememberChipDataBusWord(value, grantedCycle, wasDma: false);
            }

            return value;
        }

        public uint ReadLong(uint address)
        {
            return ReadHostLong(address);
        }

        public uint ReadLong(uint address, ref long cycle, AmigaBusAccessKind accessKind)
        {
            return ReadLong(address, ref cycle, accessKind, sampleCustomAtGrantedCycle: true);
        }

        private uint ReadLong(
            uint address,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            bool sampleCustomAtGrantedCycle)
        {
            if (IsCustomRegisterByteAddress(address))
            {
                FlushDeferredCpuDataTiming(ref cycle);
                AdvanceCpuAccessToCausalBusHorizon(AmigaBusAccessTarget.CustomRegisters, ref cycle);
                return ReadCpuCustomLong(address, ref cycle, accessKind, sampleCustomAtGrantedCycle);
            }

            var target = ClassifyTarget(address);
            // The 68040 fetches aligned longs. A six-byte gateway can start in
            // either word, and its token continues into the next fetch.
            var fetchGateway = IsHostGatewayFetchLong(address, accessKind);
            if (target == AmigaBusAccessTarget.ChipRam &&
                TryReadExactCpuDataLong(address, ref cycle, out var causalChipValue))
            {
                return causalChipValue;
            }

            if (target == AmigaBusAccessTarget.ChipRam)
            {
                var high = ReadWord(address, ref cycle, accessKind, sampleCustomAtGrantedCycle);
                cycle += AgnusChipSlotScheduler.SlotCycles;
                AdvanceCpuLongToNextCausalWordCycle(ref cycle);
                var low = ReadWord(address + 2, ref cycle, accessKind, sampleCustomAtGrantedCycle);
                if (_useFastZeroWaitAccesses)
                {
                    cycle += AgnusChipSlotScheduler.SlotCycles;
                }
                Agnus.AdvanceTo(cycle);
                return ((uint)high << 16) | low;
            }

            FlushDeferredCpuDataTimingForAccess(
                target,
                AmigaBusAccessSize.Long,
                accessKind,
                isWrite: false,
                ref cycle);
            var requestedCycle = cycle;
            if (_useFastZeroWaitAccesses)
            {
                GrantFastCpuAccessCycles(
                    target,
                    address,
                    AmigaBusAccessSize.Long,
                    cycle,
                    accessKind,
                    isWrite: false,
                    out var grantedCycle,
                    out var secondWordCycle,
                    out var completedCycle);
                AdvanceDmaAfterCpuGrantIfNeeded(target, address, requestedCycle, grantedCycle, isWrite: false);
                var fastValue = (sampleCustomAtGrantedCycle && target == AmigaBusAccessTarget.CustomRegisters) ||
                    target == AmigaBusAccessTarget.ChipRam
                    ? ReadRawLong(address, grantedCycle, secondWordCycle)
                    : fetchGateway ? ReadHostLong(address) : ReadRawLong(address);
                if (target == AmigaBusAccessTarget.ChipRam)
                {
                    RememberChipDataBusWord((ushort)(fastValue >> 16), grantedCycle, wasDma: false);
                    RememberChipDataBusWord((ushort)fastValue, secondWordCycle, wasDma: false);
                }

                cycle = completedCycle;
                return fastValue;
            }

            var access = Arbitrate(AmigaBusRequester.Cpu, accessKind, target, address, AmigaBusAccessSize.Long, cycle, isWrite: false);
            AdvanceDmaAfterCpuGrantIfNeeded(target, address, requestedCycle, access.GrantedCycle, isWrite: false);
            var value = (sampleCustomAtGrantedCycle && target == AmigaBusAccessTarget.CustomRegisters) ||
                target == AmigaBusAccessTarget.ChipRam
                ? ReadRawLong(address, access.GrantedCycle, GetSecondWordCycle(access))
                : fetchGateway ? ReadHostLong(address) : ReadRawLong(address);
            if (target == AmigaBusAccessTarget.ChipRam)
            {
                RememberChipDataBusWord((ushort)(value >> 16), access.GrantedCycle, wasDma: false);
                RememberChipDataBusWord((ushort)value, GetSecondWordCycle(access), wasDma: false);
            }

            cycle = access.CompletedCycle;
            return value;
        }

        public void WriteWord(uint address, ushort value)
        {
            WriteHostWord(address, value);
        }

        public void WriteLong(uint address, uint value)
        {
            WriteHostLong(address, value);
        }

        public void WriteLong(uint address, uint value, long cycle)
        {
            WriteLong(address, value, ref cycle, AmigaBusAccessKind.CpuDataWrite);
        }

        public void WriteLong(uint address, uint value, ref long cycle, AmigaBusAccessKind accessKind)
        {
            var target = ClassifyTarget(address);
            if (target == AmigaBusAccessTarget.ChipRam &&
                TryWriteExactCpuDataLong(address, value, ref cycle))
            {
                return;
            }

            if (target == AmigaBusAccessTarget.ChipRam)
            {
                WriteWord(address, (ushort)(value >> 16), ref cycle, accessKind);
                cycle += AgnusChipSlotScheduler.SlotCycles;
                AdvanceCpuLongToNextCausalWordCycle(ref cycle);
                WriteWord(address + 2, (ushort)value, ref cycle, accessKind);
                if (_useFastZeroWaitAccesses)
                {
                    cycle += AgnusChipSlotScheduler.SlotCycles;
                }
                Agnus.AdvanceTo(cycle);
                return;
            }

            FlushDeferredCpuDataTimingForAccess(
                target,
                AmigaBusAccessSize.Long,
                accessKind,
                isWrite: true,
                ref cycle);
            var requestedCycle = cycle;
            if (_useFastZeroWaitAccesses)
            {
                WriteCpuLongFast(target, address, value, ref cycle, accessKind, requestedCycle);
                return;
            }

            WriteCpuLongArbitrated(target, address, value, ref cycle, accessKind, requestedCycle);
        }

        public void CopyToChipRam(uint address, ReadOnlySpan<byte> data)
        {
            if (address + data.Length > _chipRam.Length)
            {
                throw new AmigaEmulationException("Load data does not fit in the emulated chip RAM map.");
            }

            data.CopyTo(_chipRam.Data.AsSpan((int)address, data.Length));
        }

        internal byte ReadHostByte(uint address)
        {
            if (TryReadHostTrapStubByte(address, out var hostTrapByte))
            {
                return hostTrapByte;
            }

            return ReadRawByte(address);
        }

        internal ushort ReadHostWord(uint address)
        {
            return (ushort)((ReadHostByte(address) << 8) | ReadHostByte(address + 1));
        }

        ushort IM68kCodeReader.ReadHostWord(uint address)
            => ReadHostWord(address);

        bool IM68kJitBus.IsJitCodeAddress(uint physicalAddress, int byteCount, M68kBusAccessKind accessKind)
        {
            _ = accessKind;
            if (byteCount <= 0)
            {
                return false;
            }

            var lastAddress = physicalAddress + (uint)(byteCount - 1);
            return IsJitSnapshotReadableAddress(physicalAddress) &&
                IsJitSnapshotReadableAddress(lastAddress);
        }

        bool IM68kJitBus.IsJitReadOnlyCodeAddress(uint physicalAddress, int byteCount, M68kBusAccessKind accessKind)
        {
            _ = accessKind;
            if (byteCount <= 0)
            {
                return false;
            }

            var lastAddress = physicalAddress + (uint)(byteCount - 1);
            return ClassifyTarget(physicalAddress) == AmigaBusAccessTarget.Rom &&
                ClassifyTarget(lastAddress) == AmigaBusAccessTarget.Rom;
        }

        ushort IM68kJitBus.ReadJitCodeWord(uint physicalAddress)
            => ReadHostWord(physicalAddress);

        uint IM68kJitBus.GetJitCodePageGeneration(uint physicalAddress)
            => GetCodePageGeneration(physicalAddress);

        bool IM68kJitBus.JitCodeRangeGenerationMatches(
            uint physicalAddress,
            int byteCount,
            uint startGeneration,
            uint endGeneration)
            => CodeRangeGenerationMatches(physicalAddress, byteCount, startGeneration, endGeneration);

        bool IM68kJitBus.TryCaptureJitCodeSnapshot(
            uint physicalRoot,
            int maxBytes,
            out M68kJitCodeSnapshot snapshot)
            => TryCaptureJitCodeSnapshot(physicalRoot, maxBytes, out snapshot);

        internal uint ReadHostLong(uint address)
        {
            return ((uint)ReadHostWord(address) << 16) | ReadHostWord(address + 2);
        }

        internal void WriteHostByte(uint address, byte value)
        {
            WriteRawByte(address, value, GetHostWriteCycle(), default(HostWritePolicy));
            NotifyHostCodeRangeWritten(address, sizeof(byte));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteHostAcceleratorByte(uint address, byte value)
        {
            if (_hostAcceleratorAccessDepth != 0 &&
                address >= _hostAcceleratorWriteWindowStart &&
                address < _hostAcceleratorWriteWindowEnd)
            {
                _hostAcceleratorWriteWindow![(int)(address - _hostAcceleratorWriteWindowStart)] = value;
                RecordHostAcceleratorDirectWrite(_hostAcceleratorWriteWindowKind, address, 1);
                return;
            }

            if (_hostAcceleratorAccessDepth != 0 && TryResolveHostAcceleratorWriteWindow(address))
            {
                _hostAcceleratorWriteWindow![checked((int)(address - _hostAcceleratorWriteWindowStart))] = value;
                RecordHostAcceleratorDirectWrite(_hostAcceleratorWriteWindowKind, address, 1);
                return;
            }

            if (_rtgVram.TryWriteByte(address, value))
            {
                return;
            }

            if (TryGetRealFastRamOffset(address, out var realFastOffset))
            {
                _realFastRam[realFastOffset] = value;
                return;
            }

            WriteByte(address, value, 0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal byte ReadHostAcceleratorByte(uint address)
        {
            if (_hostAcceleratorAccessDepth != 0 &&
                address >= _hostAcceleratorReadWindowStart &&
                address < _hostAcceleratorReadWindowEnd)
            {
                return _hostAcceleratorReadWindow?[(int)(address - _hostAcceleratorReadWindowStart)] ?? 0;
            }

            if (_hostAcceleratorAccessDepth != 0 && TryResolveHostAcceleratorReadWindow(address))
            {
                return _hostAcceleratorReadWindow?[(int)(address - _hostAcceleratorReadWindowStart)] ?? 0;
            }

            return ReadByte(address);
        }

        private bool TryResolveHostAcceleratorReadWindow(uint address)
        {
            if (TryGetRealFastRamOffset(address, out _))
            {
                _hostAcceleratorReadWindow = _realFastRam.Data;
                _hostAcceleratorReadWindowStart = RealFastRamBase;
                _hostAcceleratorReadWindowEnd = RealFastRamBase + (uint)_realFastRam.Length;
                return true;
            }

            if (!_rtgVram.IsAllocatedAddress(address))
            {
                return false;
            }

            var pageIndex = checked((int)((address - RtgVramBackend.BaseAddress) >> RtgVramBackend.PageShift));
            _hostAcceleratorReadWindow = _rtgVram.GetDirectReadPage(pageIndex);
            _hostAcceleratorReadWindowStart = RtgVramBackend.BaseAddress + ((uint)pageIndex << RtgVramBackend.PageShift);
            _hostAcceleratorReadWindowEnd = _hostAcceleratorReadWindowStart + RtgVramBackend.PageSize;
            return true;
        }

        private bool TryResolveHostAcceleratorWriteWindow(uint address)
        {
            if (TryGetRealFastRamOffset(address, out _))
            {
                _hostAcceleratorWriteWindow = _realFastRam.Data;
                _hostAcceleratorWriteWindowStart = RealFastRamBase;
                _hostAcceleratorWriteWindowEnd = RealFastRamBase + (uint)_realFastRam.Length;
                _hostAcceleratorWriteWindowKind = HostAcceleratorMemoryKind.RealFastRam;
                return true;
            }

            if (!_rtgVram.IsAllocatedAddress(address))
            {
                return false;
            }

            var pageIndex = checked((int)((address - RtgVramBackend.BaseAddress) >> RtgVramBackend.PageShift));
            _hostAcceleratorWriteWindow = _rtgVram.GetDirectWritePage(pageIndex);
            _hostAcceleratorWriteWindowStart = RtgVramBackend.BaseAddress + ((uint)pageIndex << RtgVramBackend.PageShift);
            _hostAcceleratorWriteWindowEnd = _hostAcceleratorWriteWindowStart + RtgVramBackend.PageSize;
            _hostAcceleratorWriteWindowKind = HostAcceleratorMemoryKind.RtgVram;
            return true;
        }

        internal bool TryResolveHostAcceleratorDirectMemory(
            uint address,
            int byteCount,
            out HostAcceleratorDirectMemory? memory)
        {
            if (_realFastRam.TryGetContiguousMemory(address, byteCount, out var linearMemory, out var offset))
            {
                memory = new HostAcceleratorDirectMemory(linearMemory, offset);
                return true;
            }

            if (_rtgVram.IsAllocatedRange(address, byteCount))
            {
                memory = new HostAcceleratorDirectMemory(_rtgVram, address);
                return true;
            }

            memory = null;
            return default;
        }

        /// <summary>
        /// Invokes a registered six-byte host gateway at <paramref name="address"/>,
        /// if present. Host-side callers use this before entering guest code so an
        /// already-hosted entry point need not execute a guest instruction.
        /// </summary>
        public bool TryInvokeHostGatewayAt(uint address, M68kCpuState state)
        {
            ArgumentNullException.ThrowIfNull(state);
            if (ReadHostWord(address) != HostGatewayOpcode)
            {
                return false;
            }

            var token = ((uint)ReadHostWord(address + 2) << 16) | ReadHostWord(address + 4);
            return TryInvokeHostGateway(address, token, state);
        }

        internal IDisposable BeginHostAcceleratorAccess()
        {
            if (_hostAcceleratorAccessDepth == 0)
            {
                _hostAcceleratorReadWindowStart = 0;
                _hostAcceleratorReadWindowEnd = 0;
                _hostAcceleratorWriteWindowStart = 0;
                _hostAcceleratorWriteWindowEnd = 0;
            }

            _hostAcceleratorAccessDepth++;
            return new HostAcceleratorAccessScope(this);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void RecordHostAcceleratorDirectWrite(
            HostAcceleratorMemoryKind kind,
            uint address,
            int byteCount)
        {
            if (_hostAcceleratorAccessDepth == 0)
            {
                CompleteHostAcceleratorDirectWrite(kind, address, byteCount);
                return;
            }

            var end = address + (uint)byteCount;
            if (kind == HostAcceleratorMemoryKind.RtgVram)
            {
                _hostAcceleratorRtgWriteStart = Math.Min(_hostAcceleratorRtgWriteStart, address);
                _hostAcceleratorRtgWriteEnd = Math.Max(_hostAcceleratorRtgWriteEnd, end);
            }
            else
            {
                _hostAcceleratorRealFastWriteStart = Math.Min(_hostAcceleratorRealFastWriteStart, address);
                _hostAcceleratorRealFastWriteEnd = Math.Max(_hostAcceleratorRealFastWriteEnd, end);
            }
        }

        private void EndHostAcceleratorAccess()
        {
            if (--_hostAcceleratorAccessDepth != 0)
            {
                return;
            }

            FlushHostAcceleratorDirectWrite(
                HostAcceleratorMemoryKind.RealFastRam,
                ref _hostAcceleratorRealFastWriteStart,
                ref _hostAcceleratorRealFastWriteEnd);
            FlushHostAcceleratorDirectWrite(
                HostAcceleratorMemoryKind.RtgVram,
                ref _hostAcceleratorRtgWriteStart,
                ref _hostAcceleratorRtgWriteEnd);
            _hostAcceleratorReadWindow = null;
            _hostAcceleratorReadWindowStart = 0;
            _hostAcceleratorReadWindowEnd = 0;
            _hostAcceleratorWriteWindow = null;
            _hostAcceleratorWriteWindowStart = 0;
            _hostAcceleratorWriteWindowEnd = 0;
        }

        private void FlushHostAcceleratorDirectWrite(
            HostAcceleratorMemoryKind kind,
            ref uint start,
            ref uint end)
        {
            if (start != uint.MaxValue)
            {
                CompleteHostAcceleratorDirectWrite(kind, start, checked((int)(end - start)));
                start = uint.MaxValue;
                end = 0;
            }
        }

        private void CompleteHostAcceleratorDirectWrite(
            HostAcceleratorMemoryKind kind,
            uint address,
            int byteCount)
        {
            if (kind == HostAcceleratorMemoryKind.RtgVram)
            {
                _rtgVram.CompleteDirectWrite(address, byteCount);
            }

            NotifyHostCodeRangeWritten(address, byteCount);
        }

        private sealed class HostAcceleratorAccessScope : IDisposable
        {
            private AmigaBus? _bus;

            public HostAcceleratorAccessScope(AmigaBus bus)
                => _bus = bus;

            public void Dispose()
            {
                var bus = _bus;
                _bus = null;
                bus?.EndHostAcceleratorAccess();
            }
        }

        internal void WriteHostWord(uint address, ushort value)
        {
            WriteRawWord(address, value, GetHostWriteCycle(), default(HostWritePolicy));
            NotifyHostCodeRangeWritten(address, sizeof(ushort));
        }

        internal void WriteHostLong(uint address, uint value)
        {
            var cycle = GetHostWriteCycle();
            WriteRawLong(address, value, cycle, cycle, default(HostWritePolicy));
            NotifyHostCodeRangeWritten(address, sizeof(uint));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void NotifyHostCodeRangeWritten(uint address, int byteCount)
        {
            if (byteCount > 0)
            {
                JitEligibleMemoryWritten?.Invoke(address, byteCount);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long GetHostWriteCycle()
        {
            var horizon = Math.Max(
                _agnusBusExecutor.ExecutedThroughCycle,
                Math.Max(
                    ExecutedChipBusHorizon,
                    Math.Max(Display.LiveExecutionCycle, Display.LiveCapturedThroughCycle)));
            return Math.Max(0, horizon);
        }

        public void CopyToMemory(uint address, ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return;
            }

            if (TryGetContiguousWritableSpan(address, data.Length, out var destination))
            {
                data.CopyTo(destination);
                return;
            }

            for (var i = 0; i < data.Length; i++)
            {
                WriteByte(address + (uint)i, data[i], 0);
            }
        }

        public void CopyFromMemory(uint address, Span<byte> destination)
        {
            if (destination.IsEmpty)
            {
                return;
            }

            if (TryGetContiguousReadableSpan(address, destination.Length, out var source))
            {
                source.CopyTo(destination);
                return;
            }

            for (var i = 0; i < destination.Length; i++)
            {
                destination[i] = ReadByte(address + (uint)i);
            }
        }

        public void ClearMemory(uint address, int byteCount)
        {
            if (byteCount <= 0)
            {
                return;
            }

            if (TryGetContiguousWritableSpan(address, byteCount, out var destination))
            {
                destination.Clear();
                return;
            }

            for (var i = 0; i < byteCount; i++)
            {
                WriteByte(address + (uint)i, 0, 0);
            }
        }

        public bool IsMappedMemoryRange(uint address, int byteCount)
        {
            if (byteCount < 0)
            {
                return false;
            }

            if (byteCount == 0)
            {
                return true;
            }

            return IsChipRamRange(address, byteCount) ||
                IsExpansionRamRange(address, byteCount) ||
                IsRealFastRamRange(address, byteCount) ||
                _mappedMemory.TryGetMappedReadMemory(address, byteCount, out _, out _) ||
                _rtgVram.IsAllocatedRange(address, byteCount);
        }

        /// <summary>
        /// Reports whether a complete guest span can accept CPU data writes.
        /// Read-only mapped ROM/image regions are addressable and therefore
        /// included by <see cref="IsMappedMemoryRange"/>, but they cannot be
        /// used for a guest stack frame such as the continuation LONG pushed
        /// by a host-entered 68k subroutine.
        /// </summary>
        public bool IsWritableMemoryRange(uint address, int byteCount)
        {
            if (byteCount < 0)
            {
                return false;
            }

            if (byteCount == 0)
            {
                return true;
            }

            if ((uint)(byteCount - 1) > uint.MaxValue - address)
            {
                return false;
            }

            // Mapping order is visible bus state.  A read-only ROM/image
            // overlay must mask an older writable chip/fast backing range;
            // checking the physical range first would incorrectly approve a
            // guest write that the CPU cannot perform.  Walk only the
            // requested span so partially-overlaid fields are handled with
            // the same per-byte precedence as mapped-memory writes.
            for (var offset = 0; offset < byteCount; offset++)
            {
                var current = address + (uint)offset;
                if (_mappedMemory.ContainsMappedAddress(current))
                {
                    if (!_mappedMemory.ContainsWritableMappedAddress(current))
                    {
                        return false;
                    }

                    continue;
                }

                if (IsChipRamRange(current, 1) ||
                    IsExpansionRamRange(current, 1) ||
                    IsRealFastRamRange(current, 1) ||
                    _rtgVram.IsAllocatedRange(current, 1))
                {
                    continue;
                }

                return false;
            }

            return true;
        }

        /// <summary>
        /// Reports whether a complete guest span is addressable by native
        /// OCS/ECS display DMA.  Agnus display fetches come from chip RAM;
        /// this is deliberately an address-class query rather than a timing
        /// operation so graphics.library can reject an unsafe publication
        /// before a View reaches the display scheduler.
        /// </summary>
        internal bool IsDisplayDmaRange(uint address, int byteCount)
        {
            if (byteCount <= 0 || (address & 1u) != 0)
                return false;

            return IsChipRamRange(address, byteCount);
        }

        public bool IsCpuPhysicalAddressMapped(uint address, int byteCount, AmigaBusAccessKind accessKind)
        {
            if (byteCount < 0)
            {
                return false;
            }

            if (byteCount == 0)
            {
                return true;
            }

            if ((uint)(byteCount - 1) > uint.MaxValue - address)
            {
                return false;
            }

            // An aligned 68040 fetch may include a padding word beside the gateway.
            if (byteCount == 4 && (address & 3) == 0 &&
                IsHostGatewayFetchLong(address, accessKind))
            {
                return true;
            }

            if (byteCount > 0x0100_0000)
            {
                return false;
            }

            for (var offset = 0; offset < byteCount; offset++)
            {
                var byteAddress = address + (uint)offset;
                if (!IsCpuPhysicalByteMapped(byteAddress, accessKind))
                {
                    return false;
                }
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint MaskChipDmaAddress(uint address)
        {
            return _chipDmaAddressing.Mask(address);
        }

        /// <summary>
        /// Performs an overlap-safe host-side copy when both guest ranges are
        /// contiguous memory. Returns false for ranges that require bus access.
        /// </summary>
        public bool TryCopyMemory(uint sourceAddress, uint destinationAddress, int byteCount)
        {
            if (byteCount < 0 || !TryGetContiguousReadableSpan(sourceAddress, byteCount, out var source) ||
                !TryGetContiguousWritableSpan(destinationAddress, byteCount, out var destination))
            {
                return false;
            }

            source.CopyTo(destination);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint WriteChipDmaPointerHigh(uint pointer, ushort highWord)
        {
            return _chipDmaAddressing.WritePointerHigh(pointer, highWord);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint WriteChipDmaPointerLow(uint pointer, ushort lowWord)
        {
            return _chipDmaAddressing.WritePointerLow(pointer, lowWord);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint AddChipDmaPointerOffset(uint pointer, int byteOffset)
        {
            return _chipDmaAddressing.AddPointerOffset(pointer, byteOffset);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int GetChipRamPhysicalOffset(uint address)
            => _chipRam.GetPhysicalOffset(address);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int AddChipRamPhysicalOffset(int offset, int byteOffset)
            => _chipRam.AddPhysicalOffset(offset, byteOffset);

        public PaulaDmaReadResult ReadPaulaDmaWord(uint address, long requestedCycle)
        {
            return ReadPaulaDmaWord(-1, address, requestedCycle);
        }

        public PaulaDmaReadResult ReadPaulaDmaWord(int channel, uint address, long requestedCycle)
        {
            var execution = ExecutePaulaDmaWordRead(channel, address, requestedCycle);
            return new PaulaDmaReadResult(execution.Value, execution.Access);
        }

        internal AmigaDmaWordExecutionResult ExecutePaulaDmaWordRead(int channel, uint address, long requestedCycle)
        {
            address = MaskChipDmaAddress(address);
            requestedCycle = Math.Max(0, requestedCycle);

            if (_usePaulaDmaFixedSlotFastPath &&
                _useChipSlotScheduler &&
                LiveAgnusDmaEnabled &&
                (uint)channel < AmigaConstants.PaulaChannelCount)
            {
                var fastAccess = ReserveLivePaulaDmaWordSlot(channel, address, requestedCycle);
                if (_captureBusAccesses)
                {
                    _busAccesses.Add(fastAccess);
                }

                return ExecuteDmaWordRead(address, granted: true, fastAccess);
            }

            var slotChannel = LiveAgnusDmaEnabled ? channel : -1;
            var access = Arbitrate(
                AmigaBusRequester.Paula,
                AmigaBusAccessKind.PaulaDma,
                AmigaBusAccessTarget.ChipRam,
                address,
                AmigaBusAccessSize.Word,
                requestedCycle,
                isWrite: false,
                slotChannel);
            return ExecuteDmaWordRead(address, granted: true, access);
        }

        internal bool TryExecutePaulaDmaWordReadExactSlot(
            int channel,
            uint address,
            long slotCycle,
            out AmigaDmaWordExecutionResult execution)
        {
            address = MaskChipDmaAddress(address);
            slotCycle = Math.Max(0, slotCycle);
            var request = new AmigaBusAccessRequest(
                AmigaBusRequester.Paula,
                AmigaBusAccessKind.PaulaDma,
                AmigaBusAccessTarget.ChipRam,
                address,
                AmigaBusAccessSize.Word,
                slotCycle,
                isWrite: false,
                channel);

            if (slotCycle <= _chipDataBusLatchCycle)
            {
                var staleAccess = new AmigaBusAccessResult(request, slotCycle, slotCycle);
                execution = new AmigaDmaWordExecutionResult(0, granted: false, staleAccess);
                return false;
            }

            AmigaBusAccessResult access;
            bool granted;
            if (!_useChipSlotScheduler)
            {
                access = new AmigaBusAccessResult(request, slotCycle, slotCycle);
                granted = true;
            }
            else
            {
                _agnusBusExecutor.SetBlitterPriority((Paula.Dmacon & 0x0400) != 0);
                if (Display.HasLiveDisplayWork())
                {
                    Display.CaptureLiveDisplayDmaBeforeHrmGrant(slotCycle);
                }

                granted = TryReserveExactFixedDmaSlot(request, out access);
            }

            if (granted)
            {
                CaptureDmaAccess(access);
            }

            execution = ExecuteDmaWordRead(address, granted, access);
            return granted;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private AmigaBusAccessResult ReserveLivePaulaDmaWordSlot(int channel, uint address, long requestedCycle)
        {
            _agnusBusExecutor.SetBlitterPriority((Paula.Dmacon & 0x0400) != 0);
            if (Display.HasLiveDisplayWork())
            {
                Display.CaptureLiveDisplayDmaBeforeHrmGrant(requestedCycle);
            }

            return _agnusBusExecutor.ReservePaulaDmaWordSlot(channel, address, requestedCycle);
        }

        public ushort ReadChipWordForDevice(AmigaBusRequester requester, AmigaBusAccessKind kind, uint address, long requestedCycle)
        {
            return ReadChipWordForDeviceWithResult(requester, kind, address, requestedCycle).Value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ushort ReadCurrentChipDmaWord(uint address)
        {
            address = MaskChipDmaAddress(address);
            return ReadChipDmaWord(address);
        }

        private AmigaDmaWordExecutionResult ExecuteDmaWordRead(
            uint address,
            bool granted,
            AmigaBusAccessResult access)
        {
            if (!granted)
            {
                return new AmigaDmaWordExecutionResult(0, granted: false, access);
            }

            var value = ReadChipDmaWord(address);
            if (_captureBusAccesses &&
                access.Request.Requester is (
                    AmigaBusRequester.Bitplane or AmigaBusRequester.Sprite))
            {
                var hash = _capturedFixedDisplayWordHash;
                hash = unchecked(
                    (hash ^ (ulong)access.Request.Requester) *
                    FixedDisplayWordHashPrime);
                hash = unchecked(
                    (hash ^ access.Request.Address) *
                    FixedDisplayWordHashPrime);
                hash = unchecked(
                    (hash ^ (ulong)access.GrantedCycle) *
                    FixedDisplayWordHashPrime);
                hash = unchecked(
                    (hash ^ value) *
                    FixedDisplayWordHashPrime);
                _capturedFixedDisplayWordHash = hash;
                _capturedFixedDisplayWordCount++;
            }

            RememberChipDataBusWord(
                value,
                access.GrantedCycle,
                wasDma: true,
                access.Request.Requester,
                access.Request.Kind);
            return new AmigaDmaWordExecutionResult(value, granted: true, access);
        }

        private AmigaDmaWordExecutionResult ExecuteDmaWordWrite(
            uint address,
            ushort value,
            bool granted,
            AmigaBusAccessResult access)
        {
            if (!granted)
            {
                return new AmigaDmaWordExecutionResult(0, granted: false, access);
            }

            RememberChipDataBusWord(
                value,
                access.GrantedCycle,
                wasDma: true,
                access.Request.Requester,
                access.Request.Kind);
            WriteChipDmaWord(address, value, access.GrantedCycle);
            return new AmigaDmaWordExecutionResult(value, granted: true, access);
        }

        private void CaptureDmaAccess(AmigaBusAccessResult access)
        {
            if (_captureBusAccesses)
            {
                _busAccesses.Add(access);
            }
        }

        private bool TryExecuteDisplayDmaWord(
            AmigaBusRequester requester,
            AmigaBusAccessKind kind,
            uint address,
            long requestedCycle,
            out AmigaDmaWordExecutionResult execution)
        {
            address = MaskChipDmaAddress(address);
            requestedCycle = Math.Max(0, requestedCycle);
            var request = new AmigaBusAccessRequest(
                requester,
                kind,
                AmigaBusAccessTarget.ChipRam,
                address,
                AmigaBusAccessSize.Word,
                requestedCycle,
                isWrite: false);

            AmigaBusAccessResult access;
            bool granted;
            if (!_useChipSlotScheduler)
            {
                access = new AmigaBusAccessResult(request, requestedCycle, requestedCycle);
                granted = true;
            }
            else
            {
                granted = TryReserveExactFixedDmaSlot(request, out access);
            }

            CaptureDmaAccess(access);
            execution = ExecuteDmaWordRead(address, granted, access);
            return granted;
        }

        public bool TryReadDisplayDmaWord(
            AmigaBusRequester requester,
            AmigaBusAccessKind kind,
            uint address,
            long requestedCycle,
            out ushort value,
            out AmigaBusAccessResult access)
        {
            var granted = TryExecuteDisplayDmaWord(
                requester,
                kind,
                address,
                requestedCycle,
                out var execution);
            access = execution.Access;
            value = execution.Value;
            return granted;
        }

        public ushort ReadLiveBitplaneDmaWord(uint address, long requestedCycle, out long grantedCycle)
        {
            return TryReadLiveBitplaneDmaWord(address, requestedCycle, out var value, out grantedCycle)
                ? value
                : (ushort)0;
        }

        public bool TryReadLiveBitplaneDmaWord(uint address, long requestedCycle, out ushort value, out long grantedCycle)
        {
            var execution = ExecuteLiveBitplaneDmaWordRead(address, requestedCycle);
            grantedCycle = execution.GrantedCycle;
            value = execution.Value;
            return execution.Granted;
        }

        internal bool TryReadRowBitplaneDmaWord(
            uint address,
            long requestedCycle,
            out ushort value,
            out long grantedCycle)
        {
            address = MaskChipDmaAddress(address);
            requestedCycle = Math.Max(0, requestedCycle);
            AmigaBusAccessResult access;
            bool granted;
            if (!_useChipSlotScheduler)
            {
                var request = new AmigaBusAccessRequest(
                    AmigaBusRequester.Bitplane,
                    AmigaBusAccessKind.Bitplane,
                    AmigaBusAccessTarget.ChipRam,
                    address,
                    AmigaBusAccessSize.Word,
                    requestedCycle,
                    isWrite: false);
                access = new AmigaBusAccessResult(request, requestedCycle, requestedCycle);
                granted = true;
            }
            else
            {
                granted = _agnusBusExecutor.TryCommitPlannedBitplaneSlot(
                    address,
                    requestedCycle,
                    out access);
            }

            CaptureDmaAccess(access);
            var execution = ExecuteDmaWordRead(address, granted, access);
            value = execution.Value;
            grantedCycle = access.GrantedCycle;
            return granted;
        }

        private AmigaDmaWordExecutionResult ExecuteLiveBitplaneDmaWordRead(uint address, long requestedCycle)
        {
            address = MaskChipDmaAddress(address);
            Debug.Assert(requestedCycle >= 0, "Live bitplane DMA request cycles must be non-negative.");
            AmigaBusAccessResult access;
            bool granted;
            if (!_useChipSlotScheduler)
            {
                var request = new AmigaBusAccessRequest(
                    AmigaBusRequester.Bitplane,
                    AmigaBusAccessKind.Bitplane,
                    AmigaBusAccessTarget.ChipRam,
                    address,
                    AmigaBusAccessSize.Word,
                    requestedCycle,
                    isWrite: false);
                access = new AmigaBusAccessResult(request, requestedCycle, requestedCycle);
                granted = true;
            }
            else
            {
                access = ReserveBitplaneDmaSlot(address, requestedCycle);
                granted = access.CompletedCycle > access.GrantedCycle;
            }

            CaptureDmaAccess(access);
            return ExecuteDmaWordRead(address, granted, access);
        }

        internal void ExecuteRowBitplaneDmaFetches(
            ReadOnlySpan<RowDmaBitplaneEntry> entries,
            long lineStartCycle,
            Span<ushort> values,
            Span<bool> granted,
            out int grantedCount,
            out long firstGrantedCycle,
            out long lastGrantedCycle)
            => _agnusBusExecutor.ExecuteBitplaneRowBatch(
                entries,
                lineStartCycle,
                values,
                granted,
                out grantedCount,
                out firstGrantedCycle,
                out lastGrantedCycle);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryReadRowSpriteDmaWord(
            uint address,
            long slotCycle,
            out ushort value,
            out long grantedCycle)
        {
            var granted = TryExecuteSpriteDmaWordReadExactSlot(
                address,
                slotCycle,
                out var execution);
            grantedCycle = execution.GrantedCycle;
            value = execution.Value;
            return granted;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryExecuteSpriteDmaWordReadExactSlot(
            uint address,
            long slotCycle,
            out AmigaDmaWordExecutionResult execution)
        {
            address = MaskChipDmaAddress(address);
            slotCycle = Math.Max(0, slotCycle);
            var request = new AmigaBusAccessRequest(
                AmigaBusRequester.Sprite,
                AmigaBusAccessKind.Sprite,
                AmigaBusAccessTarget.ChipRam,
                address,
                AmigaBusAccessSize.Word,
                slotCycle,
                isWrite: false);

            AmigaBusAccessResult access;
            bool granted;
            if (!_useChipSlotScheduler)
            {
                access = new AmigaBusAccessResult(request, slotCycle, slotCycle);
                granted = true;
            }
            else
            {
                granted = TryReserveExactFixedDmaSlot(request, out access);
            }

            CaptureDmaAccess(access);
            execution = ExecuteDmaWordRead(address, granted, access);
            return granted;
        }

        public ushort ReadLiveCopperDmaWord(uint address, long requestedCycle, out AmigaBusAccessResult access)
        {
            var execution = ExecuteLiveCopperDmaWordRead(address, requestedCycle);
            access = execution.Access;
            return execution.Value;
        }

        internal long PredictLiveCopperDmaWordCycle(
            uint address,
            long requestedCycle,
            bool preservePhysicalPhaseAcrossLine = false)
        {
            address = MaskChipDmaAddress(address);
            // A dormant or newly re-armed Copper may carry an old internal
            // request cycle.  It may retry from the current executed bus
            // horizon, but it may never reserve and sample a historical slot.
            requestedCycle = Math.Max(
                Math.Max(Math.Max(0, requestedCycle), _chipDataBusLatchCycle),
                _agnusBusExecutor.ExecutedThroughCycle + 1);
            return _useChipSlotScheduler
                ? _hrmSlotEngine.PredictCopperDmaWordSlot(
                    address,
                    requestedCycle,
                    preservePhysicalPhaseAcrossLine)
                : requestedCycle;
        }

        internal bool TryReadLiveCopperDmaWordExactSlot(
            uint address,
            long requestedCycle,
            long slotCycle,
            bool preservePhysicalPhaseAcrossLine,
            out ushort value,
            out AmigaBusAccessResult access)
        {
            address = MaskChipDmaAddress(address);
            requestedCycle = Math.Max(0, requestedCycle);
            slotCycle = AgnusChipSlotScheduler.AlignToSlot(Math.Max(requestedCycle, slotCycle));
            bool granted;
            if (!_useChipSlotScheduler)
            {
                var request = new AmigaBusAccessRequest(
                    AmigaBusRequester.Copper,
                    AmigaBusAccessKind.Copper,
                    AmigaBusAccessTarget.ChipRam,
                    address,
                    AmigaBusAccessSize.Word,
                    requestedCycle,
                    isWrite: false);
                access = new AmigaBusAccessResult(request, slotCycle, slotCycle);
                granted = true;
            }
            else
            {
                granted = _agnusBusExecutor.TryReserveCopperDmaWordExactSlot(
                    address,
                    requestedCycle,
                    slotCycle,
                    preservePhysicalPhaseAcrossLine,
                    out access);
            }

            CaptureDmaAccess(access);
            if (!granted)
            {
                value = 0;
                return false;
            }

            value = ExecuteDmaWordRead(address, granted: true, access).Value;
            return true;
        }

        private AmigaDmaWordExecutionResult ExecuteLiveCopperDmaWordRead(uint address, long requestedCycle)
        {
            address = MaskChipDmaAddress(address);
            Debug.Assert(requestedCycle >= 0, "Live copper DMA request cycles must be non-negative.");
            AmigaBusAccessResult access;
            if (!_useChipSlotScheduler)
            {
                var request = new AmigaBusAccessRequest(
                    AmigaBusRequester.Copper,
                    AmigaBusAccessKind.Copper,
                    AmigaBusAccessTarget.ChipRam,
                    address,
                    AmigaBusAccessSize.Word,
                    requestedCycle,
                    isWrite: false);
                access = new AmigaBusAccessResult(request, requestedCycle, requestedCycle);
            }
            else
            {
                access = ReserveCopperDmaSlot(address, requestedCycle);
            }

            CaptureDmaAccess(access);
            return ExecuteDmaWordRead(address, granted: true, access);
        }

        public bool TryReserveDisplayDmaSlot(
            AmigaBusRequester requester,
            AmigaBusAccessKind kind,
            uint address,
            long requestedCycle,
            out AmigaBusAccessResult access)
        {
            address = MaskChipDmaAddress(address);
            requestedCycle = Math.Max(0, requestedCycle);
            var request = new AmigaBusAccessRequest(
                requester,
                kind,
                AmigaBusAccessTarget.ChipRam,
                address,
                AmigaBusAccessSize.Word,
                requestedCycle,
                isWrite: false);

            if (!_useChipSlotScheduler)
            {
                access = new AmigaBusAccessResult(request, requestedCycle, requestedCycle);
                return true;
            }

            return TryReserveExactFixedDmaSlot(request, out access);
        }

        internal bool TryReserveRowBitplaneDmaSlot(uint address, long requestedCycle, out long grantedCycle)
        {
            var granted = TryReserveDisplayDmaSlot(
                AmigaBusRequester.Bitplane,
                AmigaBusAccessKind.Bitplane,
                address,
                requestedCycle,
                out var access);
            grantedCycle = access.GrantedCycle;
            return granted;
        }

        public AmigaDeviceWordReadResult ReadChipWordForDeviceWithResult(
            AmigaBusRequester requester,
            AmigaBusAccessKind kind,
            uint address,
            long requestedCycle)
        {
            var execution = ExecuteChipWordForDeviceRead(requester, kind, address, requestedCycle);
            return new AmigaDeviceWordReadResult(execution.Value, execution.Access);
        }

        internal AmigaDmaWordExecutionResult ExecuteChipWordForDeviceRead(
            AmigaBusRequester requester,
            AmigaBusAccessKind kind,
            uint address,
            long requestedCycle)
        {
            if (requester == AmigaBusRequester.Blitter &&
                kind == AmigaBusAccessKind.Blitter)
            {
                return ExecuteBlitterChipWord(address, requestedCycle, isWrite: false, writeValue: 0);
            }

            address = MaskChipDmaAddress(address);
            var access = Arbitrate(
                requester,
                kind,
                AmigaBusAccessTarget.ChipRam,
                address,
                AmigaBusAccessSize.Word,
                requestedCycle,
                isWrite: false);
            return ExecuteDmaWordRead(address, granted: true, access);
        }

        internal AmigaDmaWordExecutionResult ExecuteBlitterChipWord(
            uint address,
            long requestedCycle,
            bool isWrite,
            ushort writeValue)
        {
            address = MaskChipDmaAddress(address);
            requestedCycle = Math.Max(0, requestedCycle);
            if (requestedCycle <= ExecutedChipBusHorizon)
            {
                requestedCycle = ExecutedChipBusHorizon + 1;
            }

            AmigaBusAccessResult access;
            bool granted;
            if (!_useChipSlotScheduler || !ShouldUseChipSlotScheduler(AmigaBusAccessTarget.ChipRam))
            {
                var request = new AmigaBusAccessRequest(
                    AmigaBusRequester.Blitter,
                    AmigaBusAccessKind.Blitter,
                    AmigaBusAccessTarget.ChipRam,
                    address,
                    AmigaBusAccessSize.Word,
                    requestedCycle,
                    isWrite);
                access = new AmigaBusAccessResult(request, requestedCycle, requestedCycle);
                granted = true;
            }
            else
            {
                _agnusBusExecutor.SetBlitterPriority((Paula.Dmacon & 0x0400) != 0);
                if (LiveAgnusDmaEnabled &&
                    Display.HasLiveDisplayWork())
                {
                    // A previous grant may occupy the requested slot. Retire display
                    // reads through each new candidate before the blitter mutates RAM.
                    var candidate = FindHrmDmaCandidate(requestedCycle);
                    while (true)
                    {
                        Display.CaptureLiveDisplayDmaBeforeHrmGrant(candidate);
                        var next = FindHrmDmaCandidate(candidate);
                        if (next == candidate) break;
                        candidate = next;
                    }
                }

                access = _agnusBusExecutor.ReserveBlitterDmaWordSlot(address, requestedCycle, isWrite);
                granted = access.CompletedCycle > access.GrantedCycle;
            }

            if (granted)
            {
                CaptureDmaAccess(access);
            }

            return isWrite
                ? ExecuteDmaWordWrite(address, writeValue, granted, access)
                : ExecuteDmaWordRead(address, granted, access);
        }

        internal bool TryExecuteBlitterChipWordExactSlot(
            uint address,
            long requestedCycle,
            long slotCycle,
            bool isWrite,
            ushort writeValue,
            bool displayPrepared,
            out AmigaDmaWordExecutionResult execution)
        {
            address = MaskChipDmaAddress(address);
            requestedCycle = Math.Max(0, requestedCycle);
            slotCycle = AgnusChipSlotScheduler.AlignToSlot(Math.Max(0, slotCycle));
            if (slotCycle <= ExecutedChipBusHorizon)
            {
                var staleRequest = new AmigaBusAccessRequest(
                    AmigaBusRequester.Blitter,
                    AmigaBusAccessKind.Blitter,
                    AmigaBusAccessTarget.ChipRam,
                    address,
                    AmigaBusAccessSize.Word,
                    requestedCycle,
                    isWrite);
                var staleAccess = new AmigaBusAccessResult(staleRequest, slotCycle, slotCycle);
                execution = new AmigaDmaWordExecutionResult(0, granted: false, staleAccess);
                return false;
            }

            AmigaBusAccessResult access;
            bool granted;
            if (!_useChipSlotScheduler || !ShouldUseChipSlotScheduler(AmigaBusAccessTarget.ChipRam))
            {
                var request = new AmigaBusAccessRequest(
                    AmigaBusRequester.Blitter,
                    AmigaBusAccessKind.Blitter,
                    AmigaBusAccessTarget.ChipRam,
                    address,
                    AmigaBusAccessSize.Word,
                    requestedCycle,
                    isWrite);
                access = new AmigaBusAccessResult(request, slotCycle, slotCycle);
                granted = true;
            }
            else
            {
                _agnusBusExecutor.SetBlitterPriority((Paula.Dmacon & 0x0400) != 0);
                if (!displayPrepared)
                {
                    PrepareLiveDisplaySlotsBeforeDmaGrant(AmigaBusAccessSize.Word, slotCycle);
                }

                granted = _agnusBusExecutor.TryReserveBlitterDmaWordExactSlot(
                    address,
                    requestedCycle,
                    slotCycle,
                    isWrite,
                    out access);
            }

            if (granted)
            {
                CaptureDmaAccess(access);
            }

            execution = isWrite
                ? ExecuteDmaWordWrite(address, writeValue, granted, access)
                : ExecuteDmaWordRead(address, granted, access);
            return granted;
        }

        internal long PredictDiskDmaCompletionCycle(long requestedCycle)
        {
            requestedCycle = Math.Max(0, requestedCycle);
            if (!_useChipSlotScheduler)
            {
                return requestedCycle;
            }

            var grant = PredictDiskDmaGrantCycle(requestedCycle);
            return grant + AgnusChipSlotScheduler.SlotCycles;
        }

        internal long PredictDiskDmaGrantCycle(long requestedCycle)
        {
            requestedCycle = Math.Max(0, requestedCycle);
            if (_chipDataBusLatchCycle >= requestedCycle)
            {
                // A pending disk word may remain dormant while another
                // requester advances the shared bus. Re-arbitrate it from the
                // next causal slot instead of returning to a historical slot.
                requestedCycle = _chipDataBusLatchCycle + 1;
            }

            return _useChipSlotScheduler
                ? _hrmSlotEngine.FindNextFixedDmaSlot(requestedCycle, AgnusChipSlotOwner.Disk)
                : requestedCycle;
        }

        internal bool TryExecuteDiskDmaWordExactSlot(
            uint address,
            bool writeMode,
            ushort diskWordValue,
            long slotCycle,
            out AmigaDmaWordExecutionResult execution)
        {
            address = MaskChipDmaAddress(address);
            slotCycle = Math.Max(0, slotCycle);
            var request = new AmigaBusAccessRequest(
                AmigaBusRequester.Disk,
                AmigaBusAccessKind.DiskDma,
                AmigaBusAccessTarget.ChipRam,
                address,
                AmigaBusAccessSize.Word,
                slotCycle,
                writeMode);
            if (slotCycle <= _chipDataBusLatchCycle)
            {
                var staleAccess = new AmigaBusAccessResult(request, slotCycle, slotCycle);
                execution = new AmigaDmaWordExecutionResult(0, granted: false, staleAccess);
                return false;
            }

            AmigaBusAccessResult access;
            bool granted;
            if (!_useChipSlotScheduler)
            {
                access = new AmigaBusAccessResult(request, slotCycle, slotCycle);
                granted = true;
            }
            else
            {
                granted = TryReserveExactFixedDmaSlot(request, out access);
            }

            if (granted)
            {
                CaptureDmaAccess(access);
            }

            execution = writeMode
                ? ExecuteDmaWordRead(address, granted, access)
                : ExecuteDmaWordWrite(address, diskWordValue, granted, access);
            return granted;
        }

        internal ushort ReadChipDmaWordAtGrantedSlot(uint address, long grantedCycle)
        {
            RejectCommittedChipAccessBehindHorizon(grantedCycle);
            address = MaskChipDmaAddress(address);
            var value = ReadChipDmaWord(address);
            RememberChipDataBusWord(value, grantedCycle, wasDma: true);
            return value;
        }

        internal void WriteChipDmaWordAtGrantedSlot(uint address, ushort value, long grantedCycle)
        {
            RejectCommittedChipAccessBehindHorizon(grantedCycle);
            address = MaskChipDmaAddress(address);
            RememberChipDataBusWord(value, grantedCycle, wasDma: true);
            WriteChipDmaWord(address, value, grantedCycle);
        }

        private void RejectCommittedChipAccessBehindHorizon(long grantedCycle)
        {
            if (grantedCycle < _chipDataBusLatchCycle)
            {
                throw new InvalidOperationException(
                    $"Cannot execute a Chip RAM bus access at cycle {grantedCycle} behind the executed bus horizon {_chipDataBusLatchCycle}.");
            }
        }

        public void WriteChipWordForDevice(AmigaBusRequester requester, AmigaBusAccessKind kind, uint address, ushort value, long requestedCycle)
        {
            _ = WriteChipWordForDeviceWithResult(requester, kind, address, value, requestedCycle);
        }

        public AmigaBusAccessResult WriteChipWordForDeviceWithResult(
            AmigaBusRequester requester,
            AmigaBusAccessKind kind,
            uint address,
            ushort value,
            long requestedCycle)
        {
            if (requester == AmigaBusRequester.Blitter &&
                kind == AmigaBusAccessKind.Blitter)
            {
                return ExecuteBlitterChipWord(address, requestedCycle, isWrite: true, value).Access;
            }

            address = MaskChipDmaAddress(address);
            var access = Arbitrate(
                requester,
                kind,
                AmigaBusAccessTarget.ChipRam,
                address,
                AmigaBusAccessSize.Word,
                requestedCycle,
                isWrite: true);
            return ExecuteDmaWordWrite(address, value, granted: true, access).Access;
        }

        public void WriteDeviceWord(AmigaBusRequester requester, AmigaBusAccessKind kind, uint address, ushort value, long requestedCycle)
        {
            var target = ClassifyTarget(address);
            if (target == AmigaBusAccessTarget.CustomRegisters && requester != AmigaBusRequester.Cpu)
            {
                var grantedCycle = Math.Max(0, requestedCycle);
                MarkCopperIntreqWriteIfNeeded(requester, address, value, grantedCycle);
                WriteCustomSpaceWord(new RequesterWritePolicy(requester), address, value, grantedCycle);
                return;
            }

            var access = Arbitrate(requester, kind, target, address, AmigaBusAccessSize.Word, requestedCycle, isWrite: true);
            MarkCopperIntreqWriteIfNeeded(requester, address, value, access.GrantedCycle);
            WriteRawWord(address, value, access.GrantedCycle, new RequesterWritePolicy(requester));
        }

        private void MarkCopperIntreqWriteIfNeeded(AmigaBusRequester requester, uint address, ushort value, long cycle)
        {
            if (requester != AmigaBusRequester.Copper ||
                (value & 0x8000) == 0 ||
                (value & 0x3FFF) == 0 ||
                address < 0x00DFF000 ||
                address >= 0x00DFF200 ||
                ((address - 0x00DFF000) & 0x01FE) != 0x09C)
            {
                return;
            }

            Paula.DelayCopperInterruptRecognition(cycle, (ushort)(value & 0x3FFF));
        }

        private AmigaBusAccessResult Arbitrate(
            AmigaBusRequester requester,
            AmigaBusAccessKind kind,
            AmigaBusAccessTarget target,
            uint address,
            AmigaBusAccessSize size,
            long requestedCycle,
            bool isWrite,
            int channel = -1,
            long? cpuRequestedCycle = null)
        {
            var originalRequestedCycle = cpuRequestedCycle ?? requestedCycle;
            if (requester == AmigaBusRequester.Cpu &&
                TryGrantCpuAccessThroughLiveSlotKernel(
                    kind,
                    target,
                    address,
                    size,
                    requestedCycle,
                    isWrite,
                    out var liveGrantedCycle,
                    out _,
                    out var liveCompletedCycle))
            {
                var liveRequest = new AmigaBusAccessRequest(
                    requester,
                    kind,
                    target,
                    address,
                    size,
                    originalRequestedCycle,
                    isWrite,
                    channel);
                var liveResult = new AmigaBusAccessResult(
                    liveRequest,
                    liveGrantedCycle,
                    liveCompletedCycle);
                if (liveGrantedCycle > originalRequestedCycle)
                {
                    Agnus.RecordCpuChipWaitCycles(
                        liveGrantedCycle - originalRequestedCycle);
                }

                if (_captureBusAccesses)
                {
                    _busAccesses.Add(liveResult);
                }

                return RememberCpuBusAccess(liveResult);
            }

            var retroactiveLiveBlitterRequest =
                requester == AmigaBusRequester.Cpu &&
                AgnusLiveBlitterEnabled &&
                requestedCycle < _agnusBusExecutor.ExecutedThroughCycle;
            if (requester == AmigaBusRequester.Cpu &&
                _agnusBusExecutor.ProductionEnabled &&
                _useChipSlotScheduler &&
                target is (AmigaBusAccessTarget.ChipRam or
                    AmigaBusAccessTarget.ExpansionRam or
                    AmigaBusAccessTarget.RealTimeClock or
                    AmigaBusAccessTarget.CustomRegisters) &&
                size != AmigaBusAccessSize.Long &&
                (target == AmigaBusAccessTarget.CustomRegisters ||
                    AgnusLiveCopperEnabled ||
                    Blitter.BusPipelineActive ||
                    retroactiveLiveBlitterRequest) &&
                _hardwareScheduler.AdvanceUntilCpuGrant(
                    kind,
                    target,
                    address,
                    size,
                    searchCycle: requestedCycle,
                    requestedCycle: originalRequestedCycle,
                    isWrite,
                    out var chronologicalGrantedCycle,
                    out var chronologicalCompletedCycle) ==
                    CpuWaitGrantAdvanceResult.Granted)
            {
                // Publish the CPU request before draining DMA through its
                // physical request slot. Re-basing after that drain changes
                // the nice-blitter denial count and can reverse the owner of
                // the eventual BLTPRI arbitration slot.
                var chronologicalRequest = new AmigaBusAccessRequest(
                    requester,
                    kind,
                    target,
                    address,
                    size,
                    originalRequestedCycle,
                    isWrite,
                    channel);
                var chronologicalResult = new AmigaBusAccessResult(
                    chronologicalRequest,
                    chronologicalGrantedCycle,
                    chronologicalCompletedCycle);
                if (chronologicalGrantedCycle > originalRequestedCycle)
                {
                    Agnus.RecordCpuChipWaitCycles(
                        chronologicalGrantedCycle - originalRequestedCycle);
                }

                if (_captureBusAccesses)
                {
                    _busAccesses.Add(chronologicalResult);
                }

                return RememberCpuBusAccess(chronologicalResult);
            }

            if (requester == AmigaBusRequester.Cpu &&
                target == AmigaBusAccessTarget.CustomRegisters &&
                !isWrite)
            {
                    _hardwareScheduler.DrainForCpuAccess(target, address, requestedCycle, isWrite, size);
                if (Blitter.BusPipelineActive)
                {
                    requestedCycle = _hardwareScheduler.ExecuteThroughBlitterCpuStall(requestedCycle);
                }
            }
            else if (requester == AmigaBusRequester.Cpu &&
                (target == AmigaBusAccessTarget.ChipRam ||
                    target == AmigaBusAccessTarget.ExpansionRam ||
                    target == AmigaBusAccessTarget.RealTimeClock ||
                    target == AmigaBusAccessTarget.CustomRegisters))
            {
                _hardwareScheduler.DrainForCpuAccess(target, address, requestedCycle, isWrite, size);
                if (Blitter.BusPipelineActive)
                {
                    requestedCycle = _hardwareScheduler.ExecuteThroughBlitterCpuStall(requestedCycle);
                }
            }

            if (requester == AmigaBusRequester.Cpu && _useChipSlotScheduler)
            {
                AdvanceCpuAccessToCausalBusHorizon(target, ref requestedCycle);
            }

            requestedCycle = Math.Max(0, requestedCycle);

            if (requester == AmigaBusRequester.Cpu &&
                _agnusBusExecutor.ProductionEnabled &&
                _useChipSlotScheduler &&
                (target == AmigaBusAccessTarget.CustomRegisters ||
                    AgnusLiveCopperEnabled ||
                    Blitter.BusPipelineActive) &&
                target is (AmigaBusAccessTarget.ChipRam or
                    AmigaBusAccessTarget.ExpansionRam or
                    AmigaBusAccessTarget.RealTimeClock or
                    AmigaBusAccessTarget.CustomRegisters) &&
                size != AmigaBusAccessSize.Long &&
                _hardwareScheduler.AdvanceUntilCpuGrant(
                    kind,
                    target,
                    address,
                    size,
                    searchCycle: requestedCycle,
                    requestedCycle: originalRequestedCycle,
                    isWrite,
                    out var causalGrantedCycle,
                    out var causalCompletedCycle) == CpuWaitGrantAdvanceResult.Granted)
            {
                var causalRequest = new AmigaBusAccessRequest(
                    requester,
                    kind,
                    target,
                    address,
                    size,
                    originalRequestedCycle,
                    isWrite,
                    channel);
                var causalResult = new AmigaBusAccessResult(
                    causalRequest,
                    causalGrantedCycle,
                    causalCompletedCycle);
                if (causalGrantedCycle > originalRequestedCycle)
                {
                    Agnus.RecordCpuChipWaitCycles(causalGrantedCycle - originalRequestedCycle);
                }

                if (_captureBusAccesses)
                {
                    _busAccesses.Add(causalResult);
                }

                return RememberCpuBusAccess(causalResult);
            }

            if (requester == AmigaBusRequester.Cpu && target == AmigaBusAccessTarget.Cia)
            {
                var ciaAccessCycle = CiaPeripheralAccessTiming.AlignToCiaPeripheralAccessCycle(requestedCycle);
                var ciaRequest = new AmigaBusAccessRequest(
                    requester,
                    kind,
                    target,
                    address,
                    size,
                    originalRequestedCycle,
                    isWrite);
                var ciaResult = new AmigaBusAccessResult(ciaRequest, ciaAccessCycle, ciaAccessCycle);
                if (_captureBusAccesses)
                {
                    _busAccesses.Add(ciaResult);
                }

                Agnus.RecordCpuChipAccess(ciaResult);
                return RememberCpuBusAccess(ciaResult);
            }

            if (_useFastZeroWaitAccesses)
            {
                var fastSchedulingRequest = new AmigaBusAccessRequest(
                    requester,
                    kind,
                    target,
                    address,
                    size,
                    requestedCycle,
                    isWrite,
                    channel);
                var fastResult = new AmigaBusAccessResult(fastSchedulingRequest, requestedCycle, requestedCycle);
                var fastSlotRequest = fastSchedulingRequest;
                if (originalRequestedCycle != requestedCycle)
                {
                    fastSlotRequest = new AmigaBusAccessRequest(
                        requester,
                        kind,
                        target,
                        address,
                        size,
                        originalRequestedCycle,
                        isWrite,
                        channel);
                    fastResult = new AmigaBusAccessResult(
                        fastSlotRequest,
                        fastResult.GrantedCycle,
                        fastResult.CompletedCycle);
                }

                var fastAccess = ShouldUseChipSlotScheduler(target)
                    ? ArbitrateChipSlot(fastSlotRequest, fastResult)
                    : fastResult;
                return RememberCpuBusAccess(fastAccess);
            }

            var schedulingRequest = new AmigaBusAccessRequest(
                requester,
                kind,
                target,
                address,
                size,
                requestedCycle,
                isWrite,
                channel);
            var result = Arbiter.Arbitrate(schedulingRequest);
            var slotRequest = schedulingRequest;
            if (originalRequestedCycle != requestedCycle)
            {
                slotRequest = new AmigaBusAccessRequest(
                    requester,
                    kind,
                    target,
                    address,
                    size,
                    originalRequestedCycle,
                    isWrite,
                    channel);
                result = new AmigaBusAccessResult(
                    slotRequest,
                    result.GrantedCycle,
                    result.CompletedCycle);
            }

            if (ShouldUseChipSlotScheduler(target))
            {
                // The base grant retains the causal search bound; the slot
                // reservation must retain the transfer's original request.
                result = ArbitrateChipSlot(slotRequest, result);
            }

            if (_captureBusAccesses)
            {
                _busAccesses.Add(result);
            }

            Agnus.RecordCpuChipAccess(result);
            return RememberCpuBusAccess(result);
        }

        /// <summary>
        /// Layer 1 fast path: returns true when a chip/expansion RAM read can complete
        /// immediately without struct construction, drain, or slot arbitration.
        /// On success, grantedCycle = completedCycle = Max(0, requestedCycle).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private AmigaBusAccessResult RememberCpuBusAccess(AmigaBusAccessResult access)
        {
            if (!_captureBusAccesses || access.Request.Requester != AmigaBusRequester.Cpu)
            {
                return access;
            }

            _lastCpuBusAccess = access;
            _lastCpuBusGrantedSlot = GetMatchingLastGrantedSlot(access);
            return access;
        }

        private AgnusChipSlotSnapshot? GetMatchingLastGrantedSlot(AmigaBusAccessResult access)
        {
            var slot = _hrmSlotEngine.LastGrantedSlot;
            if (!slot.HasValue)
            {
                return null;
            }

            var value = slot.Value;
            if (value.GrantedCycle != access.GrantedCycle ||
                value.Kind != access.Request.Kind ||
                value.Address != access.Request.Address)
            {
                return null;
            }

            return value;
        }

        private void ClearChipSlots()
        {
            _agnusBusExecutor.ClearSlots();
        }

        internal void ClearLiveDisplayDmaSlotsFrom(long cycle, AgnusLiveDisplaySlotOwnerMask owners)
        {
            _agnusBusExecutor.ClearLiveDisplaySlotsFrom(cycle, owners);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private AmigaBusAccessResult ArbitrateChipSlot(AmigaBusAccessRequest request, AmigaBusAccessResult baseResult)
        {
            _agnusBusExecutor.SetBlitterPriority((Paula.Dmacon & 0x0400) != 0);
            if (request.Requester == AmigaBusRequester.Cpu)
            {
                PrepareLiveDisplayBeforeCpuHrmGrantUntilStable(
                    request.Target,
                    request.Address,
                    request.Size,
                    request.IsWrite,
                    request.Kind,
                    Math.Max(baseResult.GrantedCycle, request.RequestedCycle));
            }
            else if (LiveAgnusDmaEnabled &&
                (request.Size == AmigaBusAccessSize.Word || request.Size == AmigaBusAccessSize.Long) &&
                Display.HasLiveDisplayWork() &&
                ShouldPrepareDisplayBeforeHrmGrant(request))
            {
                var grantCycle = Math.Max(baseResult.GrantedCycle, request.RequestedCycle);
                if (ShouldPrepareDisplaySlotsOnlyBeforeHrmGrant(request))
                {
                    Display.PrepareLiveDisplaySlotsBeforeHrmGrant(grantCycle);
                }
                else
                {
                    Display.CaptureLiveDisplayDmaBeforeHrmGrant(grantCycle);
                }
            }

            var result = _agnusBusExecutor.Arbitrate(request, baseResult);
            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryReserveFixedDmaSlot(AmigaBusAccessRequest request, out AmigaBusAccessResult result)
        {
            return _agnusBusExecutor.TryReserveFixedDmaSlot(request, out result);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryReserveExactFixedDmaSlot(AmigaBusAccessRequest request, out AmigaBusAccessResult result)
        {
            return _agnusBusExecutor.TryReserveExactFixedDmaSlot(request, out result);
        }

        internal bool IsFixedDmaSlotReserved(long cycle)
        {
            return _hrmSlotEngine.IsFixedDmaReserved(cycle);
        }

        internal bool IsFixedDmaSlotReservedOrPredicted(long cycle)
        {
            cycle = AgnusChipSlotScheduler.AlignToSlot(Math.Max(0, cycle));
            if (_hrmSlotEngine.IsFixedDmaReserved(cycle))
            {
                return true;
            }

            if (!LiveAgnusDmaEnabled ||
                !Display.HasLiveDisplayWork())
            {
                return false;
            }

            var cursor = default(BlitterFixedSlotImageCursor);
            return Display.TryGetBlitterFixedDisplaySlotOwner(
                    cycle,
                    ref cursor,
                    out var owner,
                    out _) &&
                owner != CpuWaitFixedSlotOwner.Free;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private AmigaBusAccessResult ReserveBitplaneDmaSlot(uint address, long requestedCycle)
        {
            return _agnusBusExecutor.ReserveBitplaneDmaSlot(address, requestedCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private AmigaBusAccessResult ReserveCopperDmaSlot(uint address, long requestedCycle)
        {
            return _agnusBusExecutor.ReserveCopperDmaSlot(address, requestedCycle);
        }

        private bool ShouldUseChipSlotScheduler(AmigaBusAccessTarget target)
        {
            if (!_useChipSlotScheduler)
            {
                return false;
            }

            if (target == AmigaBusAccessTarget.ChipRam ||
                target == AmigaBusAccessTarget.ExpansionRam ||
                target == AmigaBusAccessTarget.RealTimeClock)
            {
                return LiveAgnusDmaEnabled || !_useFastZeroWaitAccesses;
            }

            return target == AmigaBusAccessTarget.CustomRegisters && LiveAgnusDmaEnabled;
        }

        private static bool ShouldPrepareDisplayBeforeHrmGrant(AmigaBusAccessRequest request)
        {
            return request.Requester == AmigaBusRequester.Cpu ||
                request.Requester == AmigaBusRequester.Blitter ||
                request.Requester == AmigaBusRequester.Copper ||
                request.Requester == AmigaBusRequester.Paula ||
                request.Requester == AmigaBusRequester.Disk ||
                request.Requester == AmigaBusRequester.Host;
        }

        private static bool ShouldPrepareDisplaySlotsOnlyBeforeHrmGrant(AmigaBusAccessRequest request)
            => request.Requester == AmigaBusRequester.Cpu &&
                request.Target == AmigaBusAccessTarget.CustomRegisters &&
                !request.IsWrite;

        private void RebuildCpuBusBankTable()
        {
            for (var bank = 0; bank < CpuBusBankCount; bank++)
            {
                var bankAddress = (uint)(bank << CpuBusBankShift);
                var kind = ClassifyCpuBusBank(bankAddress, out var offset);
                _cpuBusBankKinds[bank] = kind;
                _cpuBusBankOffsets[bank] = offset;
            }

            Array.Clear(_jitDirectRamBankKinds);
            Array.Clear(_jitDirectRamBankOffsets);
            PopulateJitDirectRamBanks(_expansionRam, M68kJitDirectRamBankKind.PseudoFast);
            PopulateJitDirectRamBanks(_realFastRam, M68kJitDirectRamBankKind.RealFast);

            _cpuPhysicalAddressMapGeneration++;
        }

        private void RebuildCpuBusBanksForHostGateway(uint address)
        {
            RebuildCpuBusBank(address & CpuAddressMask);
            var endAddress = address + (uint)HostGatewayInstructionLength - 1u;
            if ((address >> CpuBusBankShift) != (endAddress >> CpuBusBankShift))
            {
                RebuildCpuBusBank(endAddress & CpuAddressMask);
            }

            RebuildJitDirectRamBank(address);
            if ((address >> CpuBusBankShift) != (endAddress >> CpuBusBankShift))
            {
                RebuildJitDirectRamBank(endAddress);
            }

            _cpuPhysicalAddressMapGeneration++;
        }

        private void RebuildCpuBusBank(uint normalizedAddress)
        {
            var bank = (int)(normalizedAddress >> CpuBusBankShift);
            var bankAddress = (uint)(bank << CpuBusBankShift);
            var kind = ClassifyCpuBusBank(bankAddress, out var offset);
            _cpuBusBankKinds[bank] = kind;
            _cpuBusBankOffsets[bank] = offset;
        }

        private void RebuildJitDirectRamBank(uint address)
        {
            var bank = (int)(address >> CpuBusBankShift);
            var bankAddress = (uint)bank << CpuBusBankShift;
            _jitDirectRamBankKinds[bank] = 0;
            _jitDirectRamBankOffsets[bank] = 0;
            if (HasHostTrapInCpuBusBank(bankAddress))
            {
                return;
            }

            if (_expansionRam.TryGetContiguousMemory(
                    bankAddress,
                    CpuBusBankSize,
                    out _,
                    out var expansionOffset))
            {
                _jitDirectRamBankKinds[bank] = (byte)M68kJitDirectRamBankKind.PseudoFast;
                _jitDirectRamBankOffsets[bank] = expansionOffset;
            }
            else if (_realFastRam.TryGetContiguousMemory(
                    bankAddress,
                    CpuBusBankSize,
                    out _,
                    out var realFastOffset))
            {
                _jitDirectRamBankKinds[bank] = (byte)M68kJitDirectRamBankKind.RealFast;
                _jitDirectRamBankOffsets[bank] = realFastOffset;
            }
        }

        private void PopulateJitDirectRamBanks(
            AmigaLinearRamBackend memory,
            M68kJitDirectRamBankKind kind)
        {
            if (!memory.IsMapped || memory.Length < CpuBusBankSize)
            {
                return;
            }

            var baseAddress = memory.BaseAddress;
            var firstBank = (int)(baseAddress >> CpuBusBankShift);
            var firstBankOffset = (int)(baseAddress & (CpuBusBankSize - 1u));
            for (var bank = firstBank; bank < JitDirectRamBankCount; bank++)
            {
                var offset = ((long)(bank - firstBank) << CpuBusBankShift) - firstBankOffset;
                if (offset < 0)
                {
                    continue;
                }

                if (offset + CpuBusBankSize > memory.Length)
                {
                    break;
                }

                var bankAddress = (uint)bank << CpuBusBankShift;
                var expectedCpuKind = kind == M68kJitDirectRamBankKind.PseudoFast
                    ? CpuBusBankKind.ExpansionRam
                    : CpuBusBankKind.RealFastRam;
                if (ClassifyCpuBusBank(bankAddress, out var classifiedOffset) != expectedCpuKind ||
                    classifiedOffset != offset)
                {
                    continue;
                }

                _jitDirectRamBankKinds[bank] = (byte)kind;
                _jitDirectRamBankOffsets[bank] = (int)offset;
            }
        }

        bool IM68kJitDirectRamBus.TryGetJitDirectRamMap(out M68kJitDirectRamMap map)
        {
            map = new M68kJitDirectRamMap(
                _jitDirectRamBankKinds,
                _jitDirectRamBankOffsets,
                _expansionRam.Data,
                _realFastRam.Data,
                CpuBusBankShift,
                realFastIsZeroWait: _useChipSlotScheduler);
            return _expansionRam.Length != 0 || _realFastRam.Length != 0;
        }

        void IM68kJitDirectRamBus.ReplayJitPseudoFastAccesses(
            ref long cycle,
            int accessCount,
            ulong longAccessBits)
        {
            for (var index = 0; index < accessCount; index++)
            {
                var size = ((longAccessBits >> index) & 1UL) != 0
                    ? AmigaBusAccessSize.Long
                    : AmigaBusAccessSize.Word;
                CommitExactCpuExpansionDataTiming(
                    ExpansionRamBase,
                    size,
                    ref cycle,
                    isWrite: false,
                    AmigaBusAccessKind.CpuDataRead,
                    OcsLiveDmaScratchCpuWrite.None,
                    out _,
                    out _);
            }
        }

        long IM68kJitDirectRamBus.ReplayJitMove16PseudoFastAccesses(
            long requestCycle,
            ref long retireCycle,
            uint? sourceAddress,
            uint? destinationAddress)
        {
            var pendingCycle = requestCycle;
            if (sourceAddress is uint source)
            {
                for (var index = 0; index < 4; index++)
                {
                    CommitExactCpuExpansionDataTiming(
                        (source & ~15u) | ((source + (uint)index * 4) & 12u),
                        AmigaBusAccessSize.Long,
                        ref pendingCycle,
                        isWrite: false,
                        AmigaBusAccessKind.CpuDataRead,
                        OcsLiveDmaScratchCpuWrite.None,
                        out _,
                        out _);
                }
                retireCycle = pendingCycle;
            }

            if (destinationAddress is uint destination)
            {
                for (var index = 0; index < 4; index++)
                {
                    CommitExactCpuExpansionDataTiming(
                        (destination & ~15u) | ((destination + (uint)index * 4) & 12u),
                        AmigaBusAccessSize.Long,
                        ref pendingCycle,
                        isWrite: true,
                        AmigaBusAccessKind.CpuDataWrite,
                        OcsLiveDmaScratchCpuWrite.None,
                        out _,
                        out _);
                }
            }
            return pendingCycle;
        }

        void IM68kJitDirectRamBus.CompleteJitDirectRamWrite(uint physicalAddress, int byteCount)
            => CompleteJitZeroWaitWrite(physicalAddress, byteCount);

        private CpuBusBankKind ClassifyCpuBusBank(uint bankAddress, out int offset)
        {
            offset = 0;
            if (HasSpecialCpuBusBankOverlap(bankAddress))
            {
                return CpuBusBankKind.Special;
            }

            var bankEnd = bankAddress + CpuBusBankSize - 1u;
            var startsInOverlay = IsRomOverlayAddress(bankAddress);
            var endsInOverlay = IsRomOverlayAddress(bankEnd);
            if (startsInOverlay || endsInOverlay)
            {
                return startsInOverlay && endsInOverlay
                    ? CpuBusBankKind.RomOverlay
                    : CpuBusBankKind.Special;
            }

            var mappedOverlap = _mappedMemory.ContainsMappedAddressInRange(bankAddress, CpuBusBankSize);
            var mappedOffset = 0;
            var mappedFullBank = mappedOverlap &&
                _mappedMemory.TryGetMappedReadMemory(bankAddress, CpuBusBankSize, out _, out mappedOffset);

            var chipFullBank = _chipRam.TryGetContiguousMemory(bankAddress, CpuBusBankSize, out _, out var chipOffset);
            var realFastFullBank = _realFastRam.TryGetContiguousMemory(bankAddress, CpuBusBankSize, out _, out var realFastOffset);
            var expansionFullBank = _expansionRam.TryGetContiguousMemory(bankAddress, CpuBusBankSize, out _, out var expansionOffset);

            if (mappedOverlap)
            {
                if (!mappedFullBank || chipFullBank || realFastFullBank || expansionFullBank)
                {
                    return CpuBusBankKind.Special;
                }

                offset = mappedOffset;
                return CpuBusBankKind.MappedRom;
            }

            if (chipFullBank)
            {
                offset = chipOffset;
                return CpuBusBankKind.ChipRam;
            }

            if (realFastFullBank)
            {
                offset = realFastOffset;
                return CpuBusBankKind.RealFastRam;
            }

            if (expansionFullBank)
            {
                offset = expansionOffset;
                return CpuBusBankKind.ExpansionRam;
            }

            return CpuBusBankKind.Unmapped;
        }

        private bool HasSpecialCpuBusBankOverlap(uint bankAddress)
        {
            var bankEndExclusive = bankAddress + CpuBusBankSize;
            if (RangesOverlap(bankAddress, bankEndExclusive, 0x00DFF000u, 0x00DFF200u) ||
                RangesOverlap(bankAddress, bankEndExclusive, 0x00BFD000u, 0x00BFF000u) ||
                (_a1200PlatformIo != null &&
                 (RangesOverlap(bankAddress, bankEndExclusive, A1200PlatformIo.PcmciaStart, A1200PlatformIo.PcmciaEndExclusive) ||
                  RangesOverlap(bankAddress, bankEndExclusive, A1200PlatformIo.IdeStart, A1200PlatformIo.GayleEndExclusive) ||
                  RangesOverlap(bankAddress, bankEndExclusive, A1200PlatformIo.MotherboardResourcesStart, A1200PlatformIo.MotherboardResourcesEndExclusive))) ||
                HasHostTrapInCpuBusBank(bankAddress) ||
                (_realTimeClock != null && RangesOverlap(
                    bankAddress,
                    bankEndExclusive,
                    AmigaRealTimeClock.BaseAddress,
                    AmigaRealTimeClock.BaseAddress + AmigaRealTimeClock.ByteLength)))
            {
                return true;
            }

            if (_autoconfig.ContainsConfigurationAddress(bankAddress) ||
                _autoconfig.ContainsConfigurationAddress(bankEndExclusive - 1u) ||
                _autoconfig.ContainsConfiguredAddress(bankAddress, includeDirectRam: false) ||
                _autoconfig.ContainsConfiguredAddress(bankEndExclusive - 1u, includeDirectRam: false))
            {
                return true;
            }

            return false;
        }

        private bool HasHostTrapInCpuBusBank(uint bankAddress)
        {
            if (_hostTrapStubAddresses.Count == 0)
            {
                return false;
            }

            var bankEndExclusive = bankAddress + CpuBusBankSize;
            var overlapPrefix = (uint)HostGatewayInstructionLength - 1u;
            var firstPossibleTrapStart = bankAddress >= overlapPrefix
                ? bankAddress - overlapPrefix
                : 0u;
            var index = _hostTrapStubAddresses.BinarySearch(firstPossibleTrapStart);
            if (index < 0)
            {
                index = ~index;
            }

            return index < _hostTrapStubAddresses.Count &&
                _hostTrapStubAddresses[index] < bankEndExclusive;
        }

        private static bool RangesOverlap(uint start, uint endExclusive, uint otherStart, uint otherEndExclusive)
            => start < otherEndExclusive && otherStart < endExclusive;

        private AmigaBusAccessTarget ClassifyTarget(uint address)
        {
            if (address > CpuAddressMask)
            {
                return ClassifyTargetDetailed(address);
            }

            var bankKind = _cpuBusBankKinds[(int)(address >> CpuBusBankShift)];
            return bankKind switch
            {
                CpuBusBankKind.ChipRam => AmigaBusAccessTarget.ChipRam,
                CpuBusBankKind.ExpansionRam => AmigaBusAccessTarget.ExpansionRam,
                CpuBusBankKind.RealFastRam => AmigaBusAccessTarget.RealFastRam,
                CpuBusBankKind.RomOverlay => AmigaBusAccessTarget.Rom,
                CpuBusBankKind.MappedRom => AmigaBusAccessTarget.Rom,
                CpuBusBankKind.Unmapped => AmigaBusAccessTarget.Unmapped,
                _ => ClassifyTargetDetailed(address)
            };
        }

        private AmigaBusAccessTarget ClassifyInstructionFetchTarget(uint address)
        {
            if (address <= CpuAddressMask)
            {
                var bankKind = _cpuBusBankKinds[(int)(address >> CpuBusBankShift)];
                if (bankKind != CpuBusBankKind.Special)
                {
                    return bankKind switch
                    {
                        CpuBusBankKind.ChipRam => AmigaBusAccessTarget.ChipRam,
                        CpuBusBankKind.ExpansionRam => AmigaBusAccessTarget.ExpansionRam,
                        CpuBusBankKind.RealFastRam => AmigaBusAccessTarget.RealFastRam,
                        CpuBusBankKind.RomOverlay => AmigaBusAccessTarget.Rom,
                        CpuBusBankKind.MappedRom => AmigaBusAccessTarget.Rom,
                        CpuBusBankKind.Unmapped => AmigaBusAccessTarget.Unmapped,
                        _ => ClassifyTargetDetailed(address)
                    };
                }
            }

            if (TryReadHostTrapStubByte(address, out _))
            {
                return AmigaBusAccessTarget.HostTrap;
            }

            return ClassifyTarget(address);
        }

        private AmigaBusAccessTarget ClassifyTargetDetailed(uint address)
        {
            if (IsRomOverlayAddress(address))
            {
                return AmigaBusAccessTarget.Rom;
            }

            if (IsChipRamAddress(address))
            {
                return AmigaBusAccessTarget.ChipRam;
            }

            if (IsRealFastRamAddress(address))
            {
                return AmigaBusAccessTarget.RealFastRam;
            }

            if (_rtgVram.IsAllocatedAddress(address))
            {
                return AmigaBusAccessTarget.RtgVram;
            }

            if (_realTimeClock != null && AmigaRealTimeClock.ContainsAddress(address))
            {
                return AmigaBusAccessTarget.RealTimeClock;
            }

            if (IsExpansionRamAddress(address))
            {
                return AmigaBusAccessTarget.ExpansionRam;
            }

            if (address >= 0x00DFF000 && address < 0x00DFF200)
            {
                return AmigaBusAccessTarget.CustomRegisters;
            }

            if (TryGetCiaRegister(address, out _, out _))
            {
                return AmigaBusAccessTarget.Cia;
            }

            if (_a1200PlatformIo != null && A1200PlatformIo.ContainsAddress(address))
            {
                return AmigaBusAccessTarget.PlatformIo;
            }

            if (TryReadHostTrapStubByte(address, out _))
            {
                return AmigaBusAccessTarget.HostTrap;
            }

            if (_autoconfig.ContainsConfigurationAddress(address) ||
                _autoconfig.ContainsConfiguredAddress(address, includeDirectRam: false))
            {
                return AmigaBusAccessTarget.Rom;
            }

            if (_mappedMemory.ContainsMappedAddress(address))
            {
                return AmigaBusAccessTarget.Rom;
            }

            return AmigaBusAccessTarget.Unmapped;
        }

        private byte ReadRawByte(uint address)
        {
            return ReadRawByte(address, long.MinValue);
        }

        private byte ReadRawByte(uint address, long sampleCycle)
        {
            // Hot path: chip RAM (most common case).
            if (address < _chipRam.DecodeSize && !_romOverlayEnabled)
            {
                return _chipRamData[(int)address & _chipRamMask];
            }

            // Custom registers.
            if (address >= 0x00DFF000 && address < 0x00DFF200)
            {
                var offset = (ushort)(address - 0x00DFF000);
                return ReadCustomByte(offset, sampleCycle, hostRead: true);
            }

            // ROM overlay (only during early boot).
            if (TryReadRomOverlayByte(address, out var overlayValue))
            {
                return overlayValue;
            }

            // Chip RAM with overlay active.
            if (TryGetChipRamOffset(address, out var chipOffset))
            {
                return _chipRam[chipOffset];
            }

            if (TryGetExpansionRamOffset(address, out var expansionOffset))
            {
                return _expansionRam[expansionOffset];
            }

            if (TryGetRealFastRamOffset(address, out var realFastOffset))
            {
                return _realFastRam[realFastOffset];
            }

            if (_rtgVram.TryReadByte(address, out var rtgValue))
            {
                return rtgValue;
            }

            if (_realTimeClock != null && _realTimeClock.TryReadByte(address, out var realTimeClockValue))
            {
                return realTimeClockValue;
            }

            if (TryGetCiaRegister(address, out var cia, out var ciaRegister))
            {
                return ReadCiaRegisterValue(cia, ciaRegister);
            }

            if (_a1200PlatformIo != null && A1200PlatformIo.ContainsAddress(address))
            {
                return _a1200PlatformIo.ReadByte(address);
            }

            if (_autoconfig.TryReadByte(address, out var autoconfigValue))
            {
                return autoconfigValue;
            }

            if (_autoconfig.TryReadConfiguredByte(address, out var boardValue))
            {
                return boardValue;
            }

            if (_mappedMemory.TryReadMappedByte(address, out var value))
            {
                return value;
            }

            return 0;
        }

        private bool IsCpuPhysicalByteMapped(uint address, AmigaBusAccessKind accessKind)
        {
            if (IsRomOverlayAddress(address))
            {
                return true;
            }

            if (TryReadHostTrapStubByte(address, out _))
            {
                return true;
            }

            if (_autoconfig.ContainsConfigurationAddress(address) ||
                _autoconfig.ContainsConfiguredAddress(address, includeDirectRam: true))
            {
                return true;
            }

            if (_rtgVram.IsAllocatedAddress(address))
            {
                return true;
            }

            if (_mappedMemory.ContainsMappedAddress(address))
            {
                return true;
            }

            if (!StrictCpuPhysicalDataMapping &&
                accessKind != AmigaBusAccessKind.CpuInstructionFetch)
            {
                return true;
            }

            if (address < _chipRam.DecodeSize)
            {
                return address < _chipRam.Length;
            }

            return IsRealFastRamAddress(address) ||
                _rtgVram.IsAllocatedAddress(address) ||
                (_realTimeClock != null && AmigaRealTimeClock.ContainsAddress(address)) ||
                IsExpansionRamAddress(address) ||
                (address >= 0x00DFF000 && address < 0x00DFF200) ||
                TryGetCiaRegister(address, out _, out _) ||
                (_a1200PlatformIo != null && A1200PlatformIo.ContainsAddress(address));
        }

        private byte ReadCiaRegisterValue(AmigaCia cia, int ciaRegister, long? sampleCycle = null)
        {
            if (cia == CiaA && ciaRegister == 0)
            {
                var inputPins = sampleCycle.HasValue
                    ? Disk.ReadCiaAPortA(0xFF, sampleCycle.Value)
                    : Disk.ReadCiaAPortA(0xFF);
                inputPins = ApplyGamePortFireBits(inputPins);
                return cia.ReadPortRegister(ciaRegister, inputPins);
            }

            return cia.ReadRegister(ciaRegister);
        }

        private bool IsHostGatewayFetchLong(uint address, AmigaBusAccessKind accessKind)
            => accessKind == AmigaBusAccessKind.CpuInstructionFetch &&
                (TryReadHostTrapStubByte(address, out _) || TryReadHostTrapStubByte(address + 2, out _));

        private bool TryReadHostTrapStubByte(uint address, out byte value)
        {
            if (!HostTrapStubPageHasTrap(address))
            {
                value = 0;
                return false;
            }

            for (var offset = 0u; offset < HostGatewayInstructionLength; offset++)
            {
                var baseAddress = address - offset;
                if (!_hostTrapStubs.TryGetValue(baseAddress, out var entry) ||
                    entry.Address + offset != address)
                {
                    continue;
                }

                value = offset switch
                {
                    0 => (byte)(HostGatewayOpcode >> 8),
                    1 => (byte)(HostGatewayOpcode & 0x00FF),
                    2 => (byte)(entry.Token >> 24),
                    3 => (byte)(entry.Token >> 16),
                    4 => (byte)(entry.Token >> 8),
                    _ => (byte)entry.Token
                };
                return true;
            }

            value = 0;
            return false;
        }

        private void MarkHostTrapStubPages(uint address)
        {
            if (address > CpuAddressMask || CpuAddressMask - address < HostGatewayInstructionLength - 1)
            {
                return;
            }

            for (var offset = 0u; offset < HostGatewayInstructionLength; offset++)
            {
                _hostTrapStubPages[GetHostTrapStubPageIndex(address + offset)] = true;
            }
        }

        private void AddHostTrapStubAddress(uint address)
        {
            var index = _hostTrapStubAddresses.BinarySearch(address);
            if (index >= 0)
            {
                return;
            }

            _hostTrapStubAddresses.Insert(~index, address);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool HostTrapStubPageHasTrap(uint address)
            => address > CpuAddressMask || _hostTrapStubPages[GetHostTrapStubPageIndex(address)];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int GetHostTrapStubPageIndex(uint address)
            => (int)((address & CpuAddressMask) >> CodeGenerationPageShift);

        private bool TryReadRelocatableHostGatewayToken(uint address, out uint token)
        {
            var opcode = (ushort)((ReadRawByte(address) << 8) | ReadRawByte(address + 1));
            if (opcode != HostGatewayOpcode)
            {
                token = 0;
                return false;
            }

            token = ((uint)ReadRawByte(address + 2) << 24) |
                ((uint)ReadRawByte(address + 3) << 16) |
                ((uint)ReadRawByte(address + 4) << 8) |
                ReadRawByte(address + 5);
            return _relocatableHostTrapStubs.ContainsKey(token);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ushort ReadChipDmaWord(uint address)
        {
            return _chipRam.ReadDmaWord(address);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RememberChipDataBusWord(
            ushort value,
            long cycle,
            bool wasDma,
            AmigaBusRequester requester = AmigaBusRequester.Cpu,
            AmigaBusAccessKind kind = AmigaBusAccessKind.CpuDataRead)
        {
            if (_agnusBusExecutor?.ProductionEnabled == true &&
                cycle < _chipDataBusLatchCycle)
            {
                var owner = AmigaBusRequester.Cpu;
                AmigaBusAccessResult? horizonAccess = null;
                for (var index = _busAccesses.Count - 1; index >= 0; index--)
                {
                    if (_busAccesses[index].GrantedCycle == _chipDataBusLatchCycle)
                    {
                        owner = _busAccesses[index].Request.Requester;
                        horizonAccess = _busAccesses[index];
                        break;
                    }
                }

                var detail = horizonAccess is { } access
                    ? $", requested {access.Request.RequestedCycle}, {access.Request.Kind} at 0x{access.Request.Address:X8}"
                    : string.Empty;
                throw new InvalidOperationException(
                    $"Cannot execute a Chip RAM bus access at cycle {cycle} ({requester}/{kind}, dma={wasDma}) behind the executed bus horizon {_chipDataBusLatchCycle} ({_chipDataBusLatchRequester}/{_chipDataBusLatchKind}, dma={_chipDataBusLatchWasDma}; latest access {owner}{detail}).");
            }

            _chipDataBusLatch = value;
            _chipDataBusLatchCycle = cycle;
            _chipDataBusLatchWasDma = wasDma;
            _chipDataBusLatchRequester = requester;
            _chipDataBusLatchKind = kind;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RememberChipDataBusByte(byte value, long cycle, bool wasDma)
            => RememberChipDataBusWord((ushort)((value << 8) | value), cycle, wasDma);

        private void ResetChipDataBusLatch()
        {
            _chipDataBusLatch = 0xFFFF;
            _chipDataBusLatchCycle = long.MinValue;
            _chipDataBusLatchWasDma = false;
            _chipDataBusLatchRequester = AmigaBusRequester.Host;
            _chipDataBusLatchKind = AmigaBusAccessKind.HostTrap;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteChipDmaWord(uint address, ushort value, long grantedCycle)
        {
            _chipRam.WriteDmaWord(address, value, grantedCycle);
        }

        private ushort ReadRawWord(uint address)
        {
            // Hot path: chip RAM (most common case).
            if (address < _chipRam.DecodeSize && !_romOverlayEnabled)
            {
                var chipOffset = (int)address & _chipRamMask;
                var nextOffset = (chipOffset + 1) & _chipRamMask;
                return (ushort)((_chipRamData[chipOffset] << 8) | _chipRamData[nextOffset]);
            }

            // Custom registers.
            if (IsCustomRegisterWordAddress(address))
            {
                return ReadCustomWord((ushort)(address - 0x00DFF000), long.MinValue, hostRead: true);
            }

            // ROM overlay (only during early boot).
            if (TryReadRomOverlayWord(address, out var overlayWord))
            {
                return overlayWord;
            }

            // Chip RAM with overlay active.
            if (!IsRomOverlayAddress(address) && TryGetChipRamOffset(address, out var chipOffsetFallback))
            {
                var nextOffset = (chipOffsetFallback + 1) & (_chipRam.Length - 1);
                return (ushort)((_chipRam[chipOffsetFallback] << 8) | _chipRam[nextOffset]);
            }

            if (TryGetExpansionRamOffset(address, out var expansionOffset) &&
                expansionOffset + 1 < _expansionRam.Length)
            {
                return (ushort)((_expansionRam[expansionOffset] << 8) | _expansionRam[expansionOffset + 1]);
            }

            if (TryGetRealFastRamOffset(address, out var realFastOffset) &&
                realFastOffset + 1 < _realFastRam.Length)
            {
                return (ushort)((_realFastRam[realFastOffset] << 8) | _realFastRam[realFastOffset + 1]);
            }

            if (_realTimeClock != null &&
                (AmigaRealTimeClock.ContainsAddress(address) || AmigaRealTimeClock.ContainsAddress(address + 1)))
            {
                return (ushort)((ReadRawByte(address) << 8) | ReadRawByte(address + 1));
            }

            return (ushort)((ReadRawByte(address) << 8) | ReadRawByte(address + 1));
        }

        private ushort ReadRawWord(uint address, long sampleCycle)
        {
            // Hot path: chip RAM (most common case).
            if (address < _chipRam.DecodeSize && !_romOverlayEnabled)
            {
                if (sampleCycle != long.MinValue)
                {
                    return ReadChipDmaWord(address);
                }

                var chipOffset = (int)address & _chipRamMask;
                var nextOffset = (chipOffset + 1) & _chipRamMask;
                return (ushort)((_chipRamData[chipOffset] << 8) | _chipRamData[nextOffset]);
            }

            // Custom registers.
            if (IsCustomRegisterWordAddress(address))
            {
                return ReadCustomWord((ushort)(address - 0x00DFF000), sampleCycle, hostRead: true);
            }

            // ROM overlay (only during early boot).
            if (TryReadRomOverlayWord(address, out var overlayWord))
            {
                return overlayWord;
            }

            // Chip RAM with overlay active.
            if (!IsRomOverlayAddress(address) && TryGetChipRamOffset(address, out var chipOffsetFallback))
            {
                if (sampleCycle != long.MinValue)
                {
                    return ReadChipDmaWord(address);
                }

                var nextOffset = (chipOffsetFallback + 1) & (_chipRam.Length - 1);
                return (ushort)((_chipRam[chipOffsetFallback] << 8) | _chipRam[nextOffset]);
            }

            if (TryGetExpansionRamOffset(address, out var expansionOffset) &&
                expansionOffset + 1 < _expansionRam.Length)
            {
                return (ushort)((_expansionRam[expansionOffset] << 8) | _expansionRam[expansionOffset + 1]);
            }

            if (TryGetRealFastRamOffset(address, out var realFastOffset) &&
                realFastOffset + 1 < _realFastRam.Length)
            {
                return (ushort)((_realFastRam[realFastOffset] << 8) | _realFastRam[realFastOffset + 1]);
            }

            if (_realTimeClock != null &&
                (AmigaRealTimeClock.ContainsAddress(address) || AmigaRealTimeClock.ContainsAddress(address + 1)))
            {
                return (ushort)((ReadRawByte(address, sampleCycle) << 8) |
                    ReadRawByte(address + 1, sampleCycle));
            }

            return (ushort)((ReadRawByte(address, sampleCycle) << 8) |
                ReadRawByte(address + 1, sampleCycle));
        }

        private static bool IsCustomRegisterWordAddress(uint address)
        {
            var offset = GetCustomRegisterOffset(address);
            return offset < 0x1FF && (offset & 1) == 0;
        }

        private static bool IsCustomRegisterByteAddress(uint address)
        {
            return GetCustomRegisterOffset(address) < 0x200;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint GetCustomRegisterOffset(uint address)
        {
            return (address & CpuAddressMask) - CustomRegisterBaseAddress;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetCustomRegisterByteOffset(uint address, out ushort offset)
        {
            // A byte write may address the final odd byte; WriteCustomByte clears A0
            // before dispatching the effective 16-bit custom register write.
            var registerOffset = GetCustomRegisterOffset(address);
            if (registerOffset < 0x200)
            {
                offset = (ushort)registerOffset;
                return true;
            }

            offset = 0;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetCustomRegisterWordOffset(uint address, out ushort offset)
        {
            var registerOffset = GetCustomRegisterOffset(address);
            if (registerOffset < 0x1FF && (registerOffset & 1) == 0)
            {
                offset = (ushort)registerOffset;
                return true;
            }

            offset = 0;
            return false;
        }

        internal bool TryReadJitZeroWaitMemory(uint address, M68kOperandSize size, out uint value)
        {
            value = 0;
            if (!_useChipSlotScheduler || (size != M68kOperandSize.Byte && (address & 1) != 0))
            {
                return false;
            }

            var byteCount = GetJitMemoryByteCount(size);
            var target = ClassifyTarget(address);
            if (target == AmigaBusAccessTarget.RealFastRam)
            {
                if (!IsRealFastRamRange(address, byteCount))
                {
                    return false;
                }
            }
            else if (target == AmigaBusAccessTarget.Rom)
            {
                var lastAddress = address + (uint)(byteCount - 1);
                if (ClassifyTarget(lastAddress) != AmigaBusAccessTarget.Rom)
                {
                    return false;
                }
            }
            else if (target == AmigaBusAccessTarget.RtgVram)
            {
                if (!_rtgVram.IsAllocatedRange(address, byteCount))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }

            value = size switch
            {
                M68kOperandSize.Byte => ReadRawByte(address),
                M68kOperandSize.Word => ReadRawWord(address),
                _ => ReadRawLong(address)
            };
            return true;
        }

        bool IM68kJitFastMemoryBus.TryReadJitZeroWaitMemory(uint physicalAddress, M68kOperandSize size, out uint value)
            => TryReadJitZeroWaitMemory(physicalAddress, size, out value);

        internal bool TryWriteJitZeroWaitMemory(uint address, uint value, M68kOperandSize size)
        {
            if (!_useChipSlotScheduler || (size != M68kOperandSize.Byte && (address & 1) != 0))
            {
                return false;
            }

            var byteCount = GetJitMemoryByteCount(size);
            var target = ClassifyTarget(address);
            if (target == AmigaBusAccessTarget.RtgVram)
            {
                if (!_rtgVram.IsAllocatedRange(address, byteCount))
                {
                    return false;
                }

                if (size == M68kOperandSize.Byte)
                {
                    _rtgVram.TryWriteByte(address, (byte)value);
                }
                else if (size == M68kOperandSize.Word)
                {
                    _rtgVram.TryWriteByte(address, (byte)(value >> 8));
                    _rtgVram.TryWriteByte(address + 1, (byte)value);
                }
                else
                {
                    _rtgVram.TryWriteByte(address, (byte)(value >> 24));
                    _rtgVram.TryWriteByte(address + 1, (byte)(value >> 16));
                    _rtgVram.TryWriteByte(address + 2, (byte)(value >> 8));
                    _rtgVram.TryWriteByte(address + 3, (byte)value);
                }

                return true;
            }

            if (!IsRealFastRamRange(address, byteCount))
            {
                return false;
            }

            var realFastOffset = checked((int)(address - RealFastRamBase));
            if (size == M68kOperandSize.Byte)
            {
                _realFastRam[realFastOffset] = (byte)value;
            }
            else if (size == M68kOperandSize.Word)
            {
                _realFastRam[realFastOffset] = (byte)(value >> 8);
                _realFastRam[realFastOffset + 1] = (byte)value;
            }
            else
            {
                _realFastRam[realFastOffset] = (byte)(value >> 24);
                _realFastRam[realFastOffset + 1] = (byte)(value >> 16);
                _realFastRam[realFastOffset + 2] = (byte)(value >> 8);
                _realFastRam[realFastOffset + 3] = (byte)value;
            }

            CompleteJitZeroWaitWrite(address, byteCount);
            return true;
        }

        bool IM68kJitFastMemoryBus.TryWriteJitZeroWaitMemory(uint physicalAddress, uint value, M68kOperandSize size)
            => TryWriteJitZeroWaitMemory(physicalAddress, value, size);

        internal bool TryWriteJitMaxSpeedColorRegister(uint address, uint value, M68kOperandSize size, long cycle)
        {
            if (!_useChipSlotScheduler || size != M68kOperandSize.Word)
            {
                return false;
            }

            if (address < 0x00DFF180 || address > 0x00DFF1BE || (address & 1) != 0)
            {
                return false;
            }

            WriteCustomSpaceWord(default(CpuWritePolicy), address, (ushort)value, cycle);
            return true;
        }

        bool IM68kJitTimedMemoryBus.TryReadJitMaxSpeedDeviceRegister(
            uint physicalAddress,
            M68kOperandSize size,
            out uint value)
        {
            value = 0;
            if (!_useChipSlotScheduler ||
                size != M68kOperandSize.Byte ||
                physicalAddress != 0x00BF_E001u)
            {
                return false;
            }

            value = ReadHostByte(physicalAddress);
            return true;
        }

        bool IM68kJitTimedMemoryBus.TryWriteJitMaxSpeedDeviceRegister(
            uint physicalAddress,
            uint value,
            M68kOperandSize size,
            long cycle)
        {
            if (size == M68kOperandSize.Byte && physicalAddress == 0x00BF_E001u)
            {
                WriteHostByte(physicalAddress, (byte)value);
                return true;
            }

            return TryWriteJitMaxSpeedColorRegister(physicalAddress, value, size, cycle);
        }

        internal bool TryCaptureJitCodeSnapshot(uint root, int maxBytes, out M68kJitCodeSnapshot snapshot)
        {
            snapshot = default;
            if (maxBytes <= 0)
            {
                return false;
            }

            if (!IsJitSnapshotReadableAddress(root))
            {
                return false;
            }

            var byteCount = Math.Min(maxBytes, 4096);
            var pageCount = GetJitSnapshotPageCount(root, byteCount);
            var pages = new uint[pageCount];
            var beforeGenerations = new uint[pageCount];
            FillJitSnapshotGenerations(root, byteCount, pages, beforeGenerations);
            var bytes = new byte[byteCount];
            for (var i = 0; i < bytes.Length; i++)
            {
                var address = root + (uint)i;
                if (!IsJitSnapshotReadableAddress(address))
                {
                    return false;
                }

                bytes[i] = ReadRawByte(address);
            }

            var afterGenerations = new uint[pageCount];
            FillJitSnapshotGenerations(root, byteCount, pages, afterGenerations);
            for (var i = 0; i < beforeGenerations.Length; i++)
            {
                if (beforeGenerations[i] != afterGenerations[i])
                {
                    return false;
                }
            }

            var hostTrapStubs = new List<uint>();
            for (var offset = 0; offset + 1 < byteCount; offset += 2)
            {
                var address = root + (uint)offset;
                if (HasHostGateway(address))
                {
                    hostTrapStubs.Add(address);
                }
            }

            snapshot = new M68kJitCodeSnapshot(
                root,
                bytes,
                new M68kCodeGenerationStamp(pages, beforeGenerations),
                hostTrapStubs.ToArray());
            return true;
        }

        private bool IsJitSnapshotReadableAddress(uint address)
        {
            return ClassifyTarget(address) is
                AmigaBusAccessTarget.ExpansionRam or
                AmigaBusAccessTarget.RealFastRam or
                AmigaBusAccessTarget.Rom;
        }

        private int GetJitSnapshotPageCount(uint root, int byteCount)
        {
            var startPage = root >> CodeGenerationPageShift;
            var endPage = (root + (uint)Math.Max(0, byteCount - 1)) >> CodeGenerationPageShift;
            if (endPage < startPage)
            {
                return 1;
            }

            return checked((int)(endPage - startPage + 1));
        }

        private void FillJitSnapshotGenerations(uint root, int byteCount, uint[] pages, uint[] generations)
        {
            var startPage = root >> CodeGenerationPageShift;
            for (var i = 0; i < pages.Length; i++)
            {
                var pageAddress = (startPage + (uint)i) << CodeGenerationPageShift;
                pages[i] = pageAddress;
                generations[i] = GetCodePageGeneration(pageAddress);
            }
        }

        internal bool TryGetJitZeroWaitReadMemory(uint address, int byteCount, out byte[] memory, out int offset)
            => TryGetJitZeroWaitReadMemory(address, byteCount, out memory, out offset, out _);

        private bool TryGetJitZeroWaitReadMemory(
            uint address,
            int byteCount,
            out byte[] memory,
            out int offset,
            out M68kJitMemoryKind memoryKind)
        {
            memory = Array.Empty<byte>();
            offset = 0;
            memoryKind = M68kJitMemoryKind.FastRam;
            if (!CanUseJitZeroWaitRegion(address, byteCount))
            {
                return false;
            }

            if (TryGetRealFastRamOffset(address, out var realFastOffset) &&
                realFastOffset + byteCount <= _realFastRam.Length)
            {
                memory = _realFastRam.Data;
                offset = realFastOffset;
                memoryKind = M68kJitMemoryKind.FastRam;
                return true;
            }

            if (_rtgVram.TryGetContiguousReadMemory(address, byteCount, out memory, out offset))
            {
                memoryKind = M68kJitMemoryKind.FastRam;
                return true;
            }

            if (TryGetJitRomOverlayReadMemory(address, byteCount, out memory, out offset))
            {
                memoryKind = M68kJitMemoryKind.Overlay;
                return true;
            }

            if (_mappedMemory.TryGetMappedReadMemory(address, byteCount, out memory, out offset))
            {
                memoryKind = M68kJitMemoryKind.Rom;
                return true;
            }

            memory = Array.Empty<byte>();
            offset = 0;
            return false;
        }

        bool IM68kJitFastMemoryBus.TryGetJitZeroWaitReadMemory(
            uint physicalAddress,
            int byteCount,
            out byte[] memory,
            out int offset,
            out M68kJitMemoryKind memoryKind)
            => TryGetJitZeroWaitReadMemory(physicalAddress, byteCount, out memory, out offset, out memoryKind);

        internal bool TryGetJitZeroWaitWriteMemory(uint address, int byteCount, out byte[] memory, out int offset)
            => TryGetJitZeroWaitWriteMemory(address, byteCount, out memory, out offset, out _);

        private bool TryGetJitZeroWaitWriteMemory(
            uint address,
            int byteCount,
            out byte[] memory,
            out int offset,
            out M68kJitMemoryKind memoryKind)
        {
            memory = Array.Empty<byte>();
            offset = 0;
            memoryKind = M68kJitMemoryKind.FastRam;
            if (!CanUseJitZeroWaitRegion(address, byteCount))
            {
                return false;
            }

            if (_rtgVram.TryGetContiguousWriteMemory(address, byteCount, out memory, out offset))
            {
                memoryKind = M68kJitMemoryKind.FastRam;
                return true;
            }

            if (!TryGetRealFastRamOffset(address, out var realFastOffset) ||
                realFastOffset + byteCount > _realFastRam.Length)
            {
                return false;
            }

            memory = _realFastRam.Data;
            offset = realFastOffset;
            memoryKind = M68kJitMemoryKind.FastRam;
            return true;
        }

        bool IM68kJitFastMemoryBus.TryGetJitZeroWaitWriteMemory(
            uint physicalAddress,
            int byteCount,
            out byte[] memory,
            out int offset,
            out M68kJitMemoryKind memoryKind)
            => TryGetJitZeroWaitWriteMemory(physicalAddress, byteCount, out memory, out offset, out memoryKind);

        internal void CompleteJitZeroWaitWrite(uint address, int byteCount)
        {
            if (_rtgVram.IsAllocatedRange(address, byteCount))
            {
                _rtgVram.CompleteDirectWrite(address, byteCount);
                return;
            }

        }

        void IM68kJitFastMemoryBus.CompleteJitZeroWaitWrite(uint physicalAddress, int byteCount)
            => CompleteJitZeroWaitWrite(physicalAddress, byteCount);

        private static int GetJitMemoryByteCount(M68kOperandSize size)
        {
            return size == M68kOperandSize.Long ? 4 : size == M68kOperandSize.Word ? 2 : 1;
        }

        private bool CanUseJitZeroWaitRegion(uint address, int byteCount)
        {
            return _useChipSlotScheduler &&
                byteCount > 0 &&
                byteCount <= 4 &&
                (byteCount == 1 || (address & 1) == 0);
        }

        private bool TryGetJitRomOverlayReadMemory(uint address, int byteCount, out byte[] memory, out int offset)
        {
            return _mappedMemory.TryGetRomOverlayReadMemory(
                address,
                byteCount,
                _romOverlayEnabled,
                out memory,
                out offset);
        }

        internal uint ReadJitSlotAwareMemory(ref long cycle, uint address, M68kOperandSize size)
            => ReadJitSlotAwareMemoryUnchecked(ref cycle, address, size);

        uint IM68kJitTimedMemoryBus.ReadJitTimedMemory(ref long cycle, uint physicalAddress, M68kOperandSize size)
            => ReadJitSlotAwareMemory(ref cycle, physicalAddress, size);

        internal void WriteJitSlotAwareMemory(ref long cycle, uint address, uint value, M68kOperandSize size)
            => WriteJitSlotAwareMemoryUnchecked(ref cycle, address, value, size);

        void IM68kJitTimedMemoryBus.WriteJitTimedMemory(
            ref long cycle,
            uint physicalAddress,
            uint value,
            M68kOperandSize size)
            => WriteJitSlotAwareMemory(ref cycle, physicalAddress, value, size);

        private uint ReadJitSlotAwareMemoryUnchecked(ref long cycle, uint address, M68kOperandSize size)
        {
            if (TryReadJitExactCpuDataMemory(address, ref cycle, size, out var exactValue))
            {
                return exactValue;
            }

            var target = ClassifyTarget(address);
            if (AgnusSlotKernelSelected &&
                target == AmigaBusAccessTarget.ChipRam &&
                size == M68kOperandSize.Long)
            {
                // The two 68000 word phases must be sampled independently.
                // Selecting both slots first lets fixed DMA committed while
                // finding the low-word slot overtake the unsampled high word.
                return ReadLong(address, ref cycle, AmigaBusAccessKind.CpuDataRead);
            }

            var accessSize = ToBusAccessSize(size);
        RetryCausalGrant:
            if (_useFastZeroWaitAccesses)
            {
                var requestedCycle = cycle;
                GrantFastCpuAccessCycles(
                    target,
                    address,
                    accessSize,
                    cycle,
                    AmigaBusAccessKind.CpuDataRead,
                    isWrite: false,
                    out var fastGrantedCycle,
                    out var fastSecondWordCycle,
                    out var fastCompletedCycle);
                AdvanceDmaAfterCpuGrantIfNeeded(target, address, requestedCycle, fastGrantedCycle, isWrite: false);
                if (IsCpuChipBusGrantOvertaken(target, fastGrantedCycle))
                {
                    AdvanceCpuAccessToCausalBusHorizon(target, ref cycle);
                    goto RetryCausalGrant;
                }

                var fastValue = TryReadJitMappedMemory(target, address, size, out var fastMappedValue)
                    ? fastMappedValue
                    : ReadJitRawMemory(target, address, size, fastGrantedCycle, fastSecondWordCycle);
                RememberJitChipReadValue(target, size, fastValue, fastGrantedCycle, fastSecondWordCycle);
                cycle = fastCompletedCycle +
                    (target == AmigaBusAccessTarget.ChipRam && size == M68kOperandSize.Long
                        ? AgnusChipSlotScheduler.SlotCycles
                        : 0);
                AcknowledgeJitCiaSerialReadIfNeeded(target, address, size, cycle);
                return fastValue;
            }

            var arbitrationRequestedCycle = cycle;
            var access = Arbitrate(AmigaBusRequester.Cpu, AmigaBusAccessKind.CpuDataRead, target, address, accessSize, arbitrationRequestedCycle, isWrite: false);
            AdvanceDmaAfterCpuGrantIfNeeded(target, address, arbitrationRequestedCycle, access.GrantedCycle, isWrite: false);
            if (IsCpuChipBusGrantOvertaken(target, access.GrantedCycle))
            {
                AdvanceCpuAccessToCausalBusHorizon(target, ref cycle);
                goto RetryCausalGrant;
            }

            var value = TryReadJitMappedMemory(target, address, size, out var mappedValue)
                ? mappedValue
                : ReadJitRawMemory(target, address, size, access);
            RememberJitChipReadValue(target, size, value, access.GrantedCycle, GetSecondWordCycle(access));
            cycle = access.CompletedCycle +
                (target == AmigaBusAccessTarget.ChipRam && size == M68kOperandSize.Long
                    ? AgnusChipSlotScheduler.SlotCycles
                    : 0);
            AcknowledgeJitCiaSerialReadIfNeeded(target, address, size, cycle);
            return value;
        }

        private void RememberJitChipReadValue(
            AmigaBusAccessTarget target,
            M68kOperandSize size,
            uint value,
            long grantedCycle,
            long secondWordCycle)
        {
            if (target != AmigaBusAccessTarget.ChipRam)
            {
                return;
            }

            if (size == M68kOperandSize.Byte)
            {
                RememberChipDataBusByte((byte)value, grantedCycle, wasDma: false);
                return;
            }

            if (size == M68kOperandSize.Word)
            {
                RememberChipDataBusWord((ushort)value, grantedCycle, wasDma: false);
                return;
            }

            RememberChipDataBusWord((ushort)(value >> 16), grantedCycle, wasDma: false);
            RememberChipDataBusWord((ushort)value, secondWordCycle, wasDma: false);
        }

        private void AcknowledgeJitCiaSerialReadIfNeeded(
            AmigaBusAccessTarget target,
            uint address,
            M68kOperandSize size,
            long cycle)
        {
            if (size == M68kOperandSize.Byte &&
                target == AmigaBusAccessTarget.Cia &&
                TryGetCiaRegister(address, out var cia, out var ciaRegister) &&
                cia == CiaA &&
                ciaRegister == 0x0C)
            {
                Keyboard.AcknowledgeSerialDataRead(cycle);
            }
        }

        private void WriteJitSlotAwareMemoryUnchecked(ref long cycle, uint address, uint value, M68kOperandSize size)
        {
            if (TryWriteJitExactCpuDataMemory(address, ref cycle, value, size))
            {
                return;
            }

            var target = ClassifyTarget(address);
            if (AgnusSlotKernelSelected &&
                target == AmigaBusAccessTarget.ChipRam &&
                size == M68kOperandSize.Long)
            {
                // Commit the high word before arbitration of the low word so
                // intervening fixed DMA cannot overtake an unwritten phase.
                WriteLong(address, value, ref cycle, AmigaBusAccessKind.CpuDataWrite);
                return;
            }

            var accessSize = ToBusAccessSize(size);
        RetryCausalGrant:
            long grantedCycle;
            long secondWordCycle;
            long completedCycle;
            if (_useFastZeroWaitAccesses)
            {
                GrantFastCpuAccessCycles(
                    target,
                    address,
                    accessSize,
                    cycle,
                    AmigaBusAccessKind.CpuDataWrite,
                    isWrite: true,
                    out grantedCycle,
                    out secondWordCycle,
                    out completedCycle);
            }
            else
            {
                var access = Arbitrate(AmigaBusRequester.Cpu, AmigaBusAccessKind.CpuDataWrite, target, address, accessSize, cycle, isWrite: true);
                grantedCycle = access.GrantedCycle;
                secondWordCycle = GetSecondWordCycle(access);
                completedCycle = access.CompletedCycle;
            }

            AdvanceDmaAfterCpuGrantIfNeeded(target, address, cycle, grantedCycle, isWrite: true);
            if (IsCpuChipBusGrantOvertaken(target, grantedCycle))
            {
                AdvanceCpuAccessToCausalBusHorizon(target, ref cycle);
                goto RetryCausalGrant;
            }

            WriteJitCpuDataTarget(target, address, value, size, grantedCycle, secondWordCycle);

            cycle = completedCycle +
                (target == AmigaBusAccessTarget.ChipRam && size == M68kOperandSize.Long
                    ? AgnusChipSlotScheduler.SlotCycles
                    : 0);
        }

        private static AmigaBusAccessSize ToBusAccessSize(M68kOperandSize size)
            => size switch
            {
                M68kOperandSize.Byte => AmigaBusAccessSize.Byte,
                M68kOperandSize.Word => AmigaBusAccessSize.Word,
                _ => AmigaBusAccessSize.Long
            };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryReadJitExactCpuDataMemory(
            uint address,
            ref long cycle,
            M68kOperandSize size,
            out uint value)
        {
            if (size == M68kOperandSize.Byte &&
                TryReadExactCpuDataByte(address, ref cycle, out var byteValue))
            {
                value = byteValue;
                return true;
            }

            if (size == M68kOperandSize.Word &&
                TryReadExactCpuDataWord(address, ref cycle, out var wordValue))
            {
                value = wordValue;
                return true;
            }

            if (size == M68kOperandSize.Long &&
                TryReadExactCpuDataLong(address, ref cycle, out var longValue))
            {
                value = longValue;
                return true;
            }

            value = 0;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryWriteJitExactCpuDataMemory(
            uint address,
            ref long cycle,
            uint value,
            M68kOperandSize size)
        {
            if (size == M68kOperandSize.Byte)
            {
                return TryWriteExactCpuDataByte(address, (byte)value, ref cycle);
            }

            if (size == M68kOperandSize.Word)
            {
                return TryWriteExactCpuDataWord(address, (ushort)value, ref cycle);
            }

            return TryWriteExactCpuDataLong(address, value, ref cycle);
        }

        private uint ReadJitRawMemory(
            AmigaBusAccessTarget target,
            uint address,
            M68kOperandSize size,
            AmigaBusAccessResult access)
        {
            if (target == AmigaBusAccessTarget.Cia && size == M68kOperandSize.Byte)
            {
                return ReadJitCiaByteAtGranted(address, access.GrantedCycle);
            }

            if (target == AmigaBusAccessTarget.CustomRegisters)
            {
                return size switch
                {
                    M68kOperandSize.Byte => ReadCpuCustomByteAtGranted(
                        (ushort)(address - CustomRegisterBaseAddress),
                        access.GrantedCycle,
                        access.GrantedCycle),
                    M68kOperandSize.Word => ReadCpuCustomWordAtGranted(
                        (ushort)(address - CustomRegisterBaseAddress),
                        access.GrantedCycle,
                        access.GrantedCycle),
                    _ => ReadCpuCustomLongAtGranted(address, access.GrantedCycle, GetSecondWordCycle(access))
                };
            }

            return size switch
            {
                M68kOperandSize.Byte => ReadRawByte(address),
                M68kOperandSize.Word => ReadRawWord(address),
                _ => ReadRawLong(address)
            };
        }

        private uint ReadJitRawMemory(
            AmigaBusAccessTarget target,
            uint address,
            M68kOperandSize size,
            long grantedCycle,
            long secondWordCycle)
        {
            if (target == AmigaBusAccessTarget.Cia && size == M68kOperandSize.Byte)
            {
                return ReadJitCiaByteAtGranted(address, grantedCycle);
            }

            if (target == AmigaBusAccessTarget.CustomRegisters)
            {
                return size switch
                {
                    M68kOperandSize.Byte => ReadCpuCustomByteAtGranted(
                        (ushort)(address - CustomRegisterBaseAddress),
                        grantedCycle,
                        grantedCycle),
                    M68kOperandSize.Word => ReadCpuCustomWordAtGranted(
                        (ushort)(address - CustomRegisterBaseAddress),
                        grantedCycle,
                        grantedCycle),
                    _ => ReadCpuCustomLongAtGranted(address, grantedCycle, secondWordCycle)
                };
            }

            return size switch
            {
                M68kOperandSize.Byte => ReadRawByte(address),
                M68kOperandSize.Word => ReadRawWord(address),
                _ => ReadRawLong(address)
            };
        }

        private byte ReadJitCiaByteAtGranted(uint address, long grantedCycle)
        {
            if (!TryGetCiaRegister(address, out var cia, out var ciaRegister))
            {
                return ReadRawByte(address);
            }

            if (ciaRegister is >= 0x04 and <= 0x07)
            {
                // Keep JIT reads in lockstep with interpreter CIA timing.
                AdvanceCiaTimersTo(grantedCycle);
            }

            return ReadCiaRegisterValue(cia, ciaRegister, grantedCycle);
        }


        private bool TryReadJitMappedMemory(
            AmigaBusAccessTarget target,
            uint address,
            M68kOperandSize size,
            out uint value)
        {
            if (target == AmigaBusAccessTarget.ChipRam)
            {
                value = size switch
                {
                    M68kOperandSize.Byte => _chipRam[GetChipRamOffset(address)],
                    M68kOperandSize.Word => ReadChipDmaWord(address),
                    _ => ((uint)ReadChipDmaWord(address) << 16) | ReadChipDmaWord(address + 2)
                };
                return true;
            }

            if (target == AmigaBusAccessTarget.ExpansionRam &&
                _expansionRam.TryReadValue(address, size, out value))
            {
                return true;
            }

            if (target == AmigaBusAccessTarget.RealFastRam &&
                _realFastRam.TryReadValue(address, size, out value))
            {
                return true;
            }

            value = 0;
            return false;
        }

        private uint ReadRawLong(uint address, long firstWordCycle, long secondWordCycle)
        {
            return ((uint)ReadRawWord(address, firstWordCycle) << 16) | ReadRawWord(address + 2, secondWordCycle);
        }

        private void WriteCpuByteFast(
            AmigaBusAccessTarget target,
            uint address,
            byte value,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            long requestedCycle)
        {
            switch (target)
            {
                case AmigaBusAccessTarget.CustomRegisters:
                    WriteCpuByteFast<CustomRegisterCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                case AmigaBusAccessTarget.ChipRam:
                    WriteCpuByteFast<ChipRamCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                case AmigaBusAccessTarget.ExpansionRam:
                    WriteCpuByteFast<ExpansionRamCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                case AmigaBusAccessTarget.RealFastRam:
                    WriteCpuByteFast<RealFastRamCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                case AmigaBusAccessTarget.RtgVram:
                    WriteCpuByteFast<RtgVramCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                case AmigaBusAccessTarget.Cia:
                    WriteCpuByteFast<CiaCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                default:
                    WriteCpuByteFast<FallbackCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
            }
        }

        private void WriteCpuByteArbitrated(
            AmigaBusAccessTarget target,
            uint address,
            byte value,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            long requestedCycle)
        {
        RetryCausalGrant:
            var access = ArbitrateCpuWriteAndAdvance(target, address, AmigaBusAccessSize.Byte, cycle, accessKind, requestedCycle);
            if (IsCpuChipBusGrantOvertaken(target, access.GrantedCycle))
            {
                AdvanceCpuAccessToCausalBusHorizon(target, ref cycle);
                goto RetryCausalGrant;
            }

            switch (target)
            {
                case AmigaBusAccessTarget.CustomRegisters:
                    WriteCpuByteArbitrated<CustomRegisterCpuWriteTarget>(address, value, access.GrantedCycle);
                    break;
                case AmigaBusAccessTarget.ChipRam:
                    WriteCpuByteArbitrated<ChipRamCpuWriteTarget>(address, value, access.GrantedCycle);
                    break;
                case AmigaBusAccessTarget.ExpansionRam:
                    WriteCpuByteArbitrated<ExpansionRamCpuWriteTarget>(address, value, access.GrantedCycle);
                    break;
                case AmigaBusAccessTarget.RealFastRam:
                    WriteCpuByteArbitrated<RealFastRamCpuWriteTarget>(address, value, access.GrantedCycle);
                    break;
                case AmigaBusAccessTarget.RtgVram:
                    WriteCpuByteArbitrated<RtgVramCpuWriteTarget>(address, value, access.GrantedCycle);
                    break;
                case AmigaBusAccessTarget.Cia:
                    WriteCpuByteArbitrated<CiaCpuWriteTarget>(address, value, access.GrantedCycle);
                    break;
                default:
                    WriteCpuByteArbitrated<FallbackCpuWriteTarget>(address, value, access.GrantedCycle);
                    break;
            }

            cycle = access.CompletedCycle;
        }

        private void WriteCpuWordFast(
            AmigaBusAccessTarget target,
            uint address,
            ushort value,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            long requestedCycle)
        {
            switch (target)
            {
                case AmigaBusAccessTarget.CustomRegisters:
                    WriteCpuWordFast<CustomRegisterCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                case AmigaBusAccessTarget.ChipRam:
                    WriteCpuWordFast<ChipRamCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                case AmigaBusAccessTarget.ExpansionRam:
                    WriteCpuWordFast<ExpansionRamCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                case AmigaBusAccessTarget.RealFastRam:
                    WriteCpuWordFast<RealFastRamCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                case AmigaBusAccessTarget.RtgVram:
                    WriteCpuWordFast<RtgVramCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                default:
                    WriteCpuWordFast<FallbackCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
            }
        }

        private void WriteCpuWordArbitrated(
            AmigaBusAccessTarget target,
            uint address,
            ushort value,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            long requestedCycle)
        {
        RetryCausalGrant:
            var access = ArbitrateCpuWriteAndAdvance(target, address, AmigaBusAccessSize.Word, cycle, accessKind, requestedCycle);
            if (IsCpuChipBusGrantOvertaken(target, access.GrantedCycle))
            {
                AdvanceCpuAccessToCausalBusHorizon(target, ref cycle);
                goto RetryCausalGrant;
            }

            switch (target)
            {
                case AmigaBusAccessTarget.CustomRegisters:
                    WriteCpuWordArbitrated<CustomRegisterCpuWriteTarget>(address, value, access.GrantedCycle);
                    break;
                case AmigaBusAccessTarget.ChipRam:
                    WriteCpuWordArbitrated<ChipRamCpuWriteTarget>(address, value, access.GrantedCycle);
                    break;
                case AmigaBusAccessTarget.ExpansionRam:
                    WriteCpuWordArbitrated<ExpansionRamCpuWriteTarget>(address, value, access.GrantedCycle);
                    break;
                case AmigaBusAccessTarget.RealFastRam:
                    WriteCpuWordArbitrated<RealFastRamCpuWriteTarget>(address, value, access.GrantedCycle);
                    break;
                case AmigaBusAccessTarget.RtgVram:
                    WriteCpuWordArbitrated<RtgVramCpuWriteTarget>(address, value, access.GrantedCycle);
                    break;
                default:
                    WriteCpuWordArbitrated<FallbackCpuWriteTarget>(address, value, access.GrantedCycle);
                    break;
            }

            cycle = access.CompletedCycle;
        }

        private void WriteCpuLongFast(
            AmigaBusAccessTarget target,
            uint address,
            uint value,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            long requestedCycle)
        {
            switch (target)
            {
                case AmigaBusAccessTarget.CustomRegisters:
                    WriteCpuCustomRegisterLongSplit(address, value, ref cycle, accessKind, requestedCycle);
                    break;
                case AmigaBusAccessTarget.ChipRam:
                    WriteCpuLongFast<ChipRamCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                case AmigaBusAccessTarget.ExpansionRam:
                    WriteCpuLongFast<ExpansionRamCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                case AmigaBusAccessTarget.RealFastRam:
                    WriteCpuLongFast<RealFastRamCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                case AmigaBusAccessTarget.RtgVram:
                    WriteCpuLongFast<RtgVramCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
                default:
                    WriteCpuLongFast<FallbackCpuWriteTarget>(target, address, value, ref cycle, accessKind, requestedCycle);
                    break;
            }
        }

        private void WriteCpuLongArbitrated(
            AmigaBusAccessTarget target,
            uint address,
            uint value,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            long requestedCycle)
        {
            if (target == AmigaBusAccessTarget.CustomRegisters)
            {
                WriteCpuCustomRegisterLongSplit(address, value, ref cycle, accessKind, requestedCycle);
                return;
            }

        RetryCausalGrant:
            var access = ArbitrateCpuWriteAndAdvance(target, address, AmigaBusAccessSize.Long, cycle, accessKind, requestedCycle);
            if (IsCpuChipBusGrantOvertaken(target, access.GrantedCycle))
            {
                AdvanceCpuAccessToCausalBusHorizon(target, ref cycle);
                goto RetryCausalGrant;
            }

            var secondWordCycle = GetSecondWordCycle(access);
            switch (target)
            {
                case AmigaBusAccessTarget.ChipRam:
                    WriteCpuLongArbitrated<ChipRamCpuWriteTarget>(address, value, access.GrantedCycle, secondWordCycle);
                    break;
                case AmigaBusAccessTarget.ExpansionRam:
                    WriteCpuLongArbitrated<ExpansionRamCpuWriteTarget>(address, value, access.GrantedCycle, secondWordCycle);
                    break;
                case AmigaBusAccessTarget.RealFastRam:
                    WriteCpuLongArbitrated<RealFastRamCpuWriteTarget>(address, value, access.GrantedCycle, secondWordCycle);
                    break;
                case AmigaBusAccessTarget.RtgVram:
                    WriteCpuLongArbitrated<RtgVramCpuWriteTarget>(address, value, access.GrantedCycle, secondWordCycle);
                    break;
                default:
                    WriteCpuLongArbitrated<FallbackCpuWriteTarget>(address, value, access.GrantedCycle, secondWordCycle);
                    break;
            }

            cycle = access.CompletedCycle;
        }

        private void WriteCpuByteFast<TTarget>(
            AmigaBusAccessTarget target,
            uint address,
            byte value,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            long requestedCycle)
            where TTarget : struct, ICpuWriteTarget
        {
        RetryCausalGrant:
            GrantFastCpuAccessCycles(
                target,
                address,
                AmigaBusAccessSize.Byte,
                cycle,
                accessKind,
                isWrite: true,
                out var grantedCycle,
                out _,
                out var completedCycle);
            AdvanceDmaAfterCpuGrantIfNeeded(target, address, requestedCycle, grantedCycle, isWrite: true);
            if (IsCpuChipBusGrantOvertaken(target, grantedCycle))
            {
                AdvanceCpuAccessToCausalBusHorizon(target, ref cycle);
                goto RetryCausalGrant;
            }

            default(TTarget).WriteByte(this, address, value, grantedCycle);
            cycle = completedCycle;
        }

        private void WriteCpuByteArbitrated<TTarget>(
            uint address,
            byte value,
            long grantedCycle)
            where TTarget : struct, ICpuWriteTarget
        {
            default(TTarget).WriteByte(this, address, value, grantedCycle);
        }

        private void WriteCpuWordFast<TTarget>(
            AmigaBusAccessTarget target,
            uint address,
            ushort value,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            long requestedCycle)
            where TTarget : struct, ICpuWriteTarget
        {
        RetryCausalGrant:
            GrantFastCpuAccessCycles(
                target,
                address,
                AmigaBusAccessSize.Word,
                cycle,
                accessKind,
                isWrite: true,
                out var grantedCycle,
                out _,
                out var completedCycle);
            AdvanceDmaAfterCpuGrantIfNeeded(target, address, requestedCycle, grantedCycle, isWrite: true);
            if (IsCpuChipBusGrantOvertaken(target, grantedCycle))
            {
                AdvanceCpuAccessToCausalBusHorizon(target, ref cycle);
                goto RetryCausalGrant;
            }

            default(TTarget).WriteWord(this, address, value, grantedCycle);
            cycle = completedCycle;
        }

        private void WriteCpuWordArbitrated<TTarget>(
            uint address,
            ushort value,
            long grantedCycle)
            where TTarget : struct, ICpuWriteTarget
        {
            default(TTarget).WriteWord(this, address, value, grantedCycle);
        }

        private void WriteCpuLongFast<TTarget>(
            AmigaBusAccessTarget target,
            uint address,
            uint value,
            ref long cycle,
            AmigaBusAccessKind accessKind,
            long requestedCycle)
            where TTarget : struct, ICpuWriteTarget
        {
        RetryCausalGrant:
            GrantFastCpuAccessCycles(
                target,
                address,
                AmigaBusAccessSize.Long,
                cycle,
                accessKind,
                isWrite: true,
                out var grantedCycle,
                out var secondWordCycle,
                out var completedCycle);
            AdvanceDmaAfterCpuGrantIfNeeded(target, address, requestedCycle, grantedCycle, isWrite: true);
            if (IsCpuChipBusGrantOvertaken(target, grantedCycle))
            {
                AdvanceCpuAccessToCausalBusHorizon(target, ref cycle);
                goto RetryCausalGrant;
            }

            default(TTarget).WriteLong(this, address, value, grantedCycle, secondWordCycle);
            cycle = completedCycle;
        }

        private void WriteCpuLongArbitrated<TTarget>(
            uint address,
            uint value,
            long firstWordCycle,
            long secondWordCycle)
            where TTarget : struct, ICpuWriteTarget
        {
            default(TTarget).WriteLong(this, address, value, firstWordCycle, secondWordCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private AmigaBusAccessResult ArbitrateCpuWriteAndAdvance(
            AmigaBusAccessTarget target,
            uint address,
            AmigaBusAccessSize size,
            long cycle,
            AmigaBusAccessKind accessKind,
            long requestedCycle)
        {
            var access = Arbitrate(
                AmigaBusRequester.Cpu,
                accessKind,
                target,
                address,
                size,
                cycle,
                isWrite: true,
                cpuRequestedCycle: requestedCycle);
            AdvanceDmaAfterCpuGrantIfNeeded(target, address, requestedCycle, access.GrantedCycle, isWrite: true);
            return access;
        }

        private void WriteJitCpuDataTarget(
            AmigaBusAccessTarget target,
            uint address,
            uint value,
            M68kOperandSize size,
            long grantedCycle,
            long secondWordCycle)
        {
            switch (target)
            {
                case AmigaBusAccessTarget.CustomRegisters:
                    WriteJitCpuDataTarget<CustomRegisterCpuWriteTarget>(address, value, size, grantedCycle, secondWordCycle);
                    break;
                case AmigaBusAccessTarget.ChipRam:
                    WriteJitCpuDataTarget<ChipRamCpuWriteTarget>(address, value, size, grantedCycle, secondWordCycle);
                    break;
                case AmigaBusAccessTarget.ExpansionRam:
                    WriteJitCpuDataTarget<ExpansionRamCpuWriteTarget>(address, value, size, grantedCycle, secondWordCycle);
                    break;
                case AmigaBusAccessTarget.RealFastRam:
                    WriteJitCpuDataTarget<RealFastRamCpuWriteTarget>(address, value, size, grantedCycle, secondWordCycle);
                    break;
                case AmigaBusAccessTarget.RtgVram:
                    WriteJitCpuDataTarget<RtgVramCpuWriteTarget>(address, value, size, grantedCycle, secondWordCycle);
                    break;
                case AmigaBusAccessTarget.Cia when size == M68kOperandSize.Byte:
                    WriteJitCpuDataTarget<CiaCpuWriteTarget>(address, value, size, grantedCycle, secondWordCycle);
                    break;
                default:
                    WriteJitCpuDataTarget<FallbackCpuWriteTarget>(address, value, size, grantedCycle, secondWordCycle);
                    break;
            }
        }

        private void WriteJitCpuDataTarget<TTarget>(
            uint address,
            uint value,
            M68kOperandSize size,
            long grantedCycle,
            long secondWordCycle)
            where TTarget : struct, ICpuWriteTarget
        {
            if (size == M68kOperandSize.Byte)
            {
                default(TTarget).WriteByte(this, address, (byte)value, grantedCycle);
                return;
            }

            if (size == M68kOperandSize.Word)
            {
                default(TTarget).WriteWord(this, address, (ushort)value, grantedCycle);
                return;
            }

            default(TTarget).WriteLong(this, address, value, grantedCycle, secondWordCycle);
        }

        private void WriteCpuCiaByte(uint address, byte value, long grantedCycle)
        {
            if (!TryGetCiaRegister(address, out var cia, out var ciaRegister))
            {
                WriteRawByte(address, value, grantedCycle, default(CpuWritePolicy));
                return;
            }

            cia.WriteRegister(ciaRegister, value, grantedCycle, _pendingCiaInterrupts);
            _hardwareScheduler.NotifyWorkScheduled(grantedCycle);
            if (cia == CiaA && ciaRegister == 0)
            {
                UpdateCiaAPortAOutputSideEffects();
            }

            if (cia == CiaA && ciaRegister == 2)
            {
                UpdateCiaAPortAOutputSideEffects();
            }

            if (cia == CiaB && ciaRegister is 1 or 3)
            {
                Disk.WriteCiaBRegister(1, cia.ReadPortRegister(1, 0xFF), grantedCycle);
            }
        }

        private void WriteCpuChipRamByte(uint address, byte value, long grantedCycle)
        {
            if (!TryGetChipRamOffset(address, out var chipOffset))
            {
                WriteRawByte(address, value, grantedCycle, default(CpuWritePolicy));
                return;
            }

            RememberChipDataBusByte(value, grantedCycle, wasDma: false);
            _chipRam.WriteByteAtOffset(chipOffset, value, grantedCycle);
            RememberCpuChipRamWrite(address, value, M68kOperandSize.Byte, grantedCycle);
        }

        private void WriteCpuChipRamWord(uint address, ushort value, long grantedCycle)
        {
            if (!TryGetChipRamOffset(address, out var chipOffset))
            {
                WriteRawWord(address, value, grantedCycle, default(CpuWritePolicy));
                return;
            }

            RememberChipDataBusWord(value, grantedCycle, wasDma: false);
            _chipRam.WriteWordAtOffset(chipOffset, value, grantedCycle);
            RememberCpuChipRamWrite(address, value, M68kOperandSize.Word, grantedCycle);
        }

        private void WriteCpuChipRamLong(uint address, uint value, long firstWordCycle, long secondWordCycle)
        {
            WriteCpuChipRamWord(address, (ushort)(value >> 16), firstWordCycle);
            WriteCpuChipRamWord(address + 2, (ushort)value, secondWordCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RememberCpuChipRamWrite(uint address, uint value, M68kOperandSize size, long grantedCycle)
        {
            var trace = _cpuChipRamWriteTrace;
            if (trace == null)
            {
                return;
            }

            var byteCount = size == M68kOperandSize.Byte ? 1u : size == M68kOperandSize.Word ? 2u : 4u;
            if (address + byteCount <= _cpuChipRamWriteTraceStart ||
                address >= _cpuChipRamWriteTraceEndExclusive)
            {
                return;
            }

            trace.Add(new CpuChipRamWriteTrace(address, value, size, grantedCycle));
        }

        private void WriteCpuExpansionRamByte(uint address, byte value, long grantedCycle)
        {
            if (!TryGetExpansionRamOffset(address, out var expansionOffset))
            {
                WriteRawByte(address, value, grantedCycle, default(CpuWritePolicy));
                return;
            }

            _expansionRam[expansionOffset] = value;
        }

        private void WriteCpuExpansionRamWord(uint address, ushort value, long grantedCycle)
        {
            if (!TryGetExpansionRamOffset(address, out var expansionOffset) ||
                expansionOffset + 1 >= _expansionRam.Length)
            {
                WriteRawWord(address, value, grantedCycle, default(CpuWritePolicy));
                return;
            }

            _expansionRam[expansionOffset] = (byte)(value >> 8);
            _expansionRam[expansionOffset + 1] = (byte)value;
        }

        private void WriteCpuExpansionRamLong(uint address, uint value, long firstWordCycle, long secondWordCycle)
        {
            WriteCpuExpansionRamWord(address, (ushort)(value >> 16), firstWordCycle);
            WriteCpuExpansionRamWord(address + 2, (ushort)value, secondWordCycle);
        }

        private void WriteCpuRealFastRamByte(uint address, byte value, long grantedCycle)
        {
            if (!TryGetRealFastRamOffset(address, out var realFastOffset))
            {
                WriteRawByte(address, value, grantedCycle, default(CpuWritePolicy));
                return;
            }

            _realFastRam[realFastOffset] = value;
        }

        private void WriteCpuRealFastRamWord(uint address, ushort value, long grantedCycle)
        {
            if (!TryGetRealFastRamOffset(address, out var realFastOffset) ||
                realFastOffset + 1 >= _realFastRam.Length)
            {
                WriteRawWord(address, value, grantedCycle, default(CpuWritePolicy));
                return;
            }

            _realFastRam[realFastOffset] = (byte)(value >> 8);
            _realFastRam[realFastOffset + 1] = (byte)value;
        }

        private void WriteCpuRealFastRamLong(uint address, uint value, long firstWordCycle, long secondWordCycle)
        {
            WriteCpuRealFastRamWord(address, (ushort)(value >> 16), firstWordCycle);
            WriteCpuRealFastRamWord(address + 2, (ushort)value, secondWordCycle);
        }

        private void WriteCpuRtgVramByte(uint address, byte value, long grantedCycle)
        {
            _ = grantedCycle;
            if (!_rtgVram.TryWriteByte(address, value))
            {
                WriteRawByte(address, value, grantedCycle, default(CpuWritePolicy));
				return;
            }

        }

        private void WriteCpuRtgVramWord(uint address, ushort value, long grantedCycle)
        {
            if (!_rtgVram.IsAllocatedRange(address, 2))
            {
                WriteRawWord(address, value, grantedCycle, default(CpuWritePolicy));
                return;
            }

            _rtgVram.TryWriteByte(address, (byte)(value >> 8));
            _rtgVram.TryWriteByte(address + 1, (byte)value);
        }

        private void WriteCpuRtgVramLong(uint address, uint value, long firstWordCycle, long secondWordCycle)
        {
            WriteCpuRtgVramWord(address, (ushort)(value >> 16), firstWordCycle);
            WriteCpuRtgVramWord(address + 2, (ushort)value, secondWordCycle);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteRawByte(uint address, byte value, long grantedCycle)
            => WriteRawByte(address, value, grantedCycle, default(CpuWritePolicy));

        private void WriteRawByte(uint address, byte value, long grantedCycle, AmigaBusRequester requester)
        {
            if (requester == AmigaBusRequester.Cpu)
            {
                WriteRawByte(address, value, grantedCycle, default(CpuWritePolicy));
                return;
            }

            if (requester == AmigaBusRequester.Host)
            {
                WriteRawByte(address, value, grantedCycle, default(HostWritePolicy));
                return;
            }

            WriteRawByte(address, value, grantedCycle, new RequesterWritePolicy(requester));
        }

        private void WriteRawByte<TPolicy>(
            uint address,
            byte value,
            long grantedCycle,
            TPolicy policy)
            where TPolicy : struct, IBusWritePolicy
        {
            if (TryGetChipRamOffset(address, out var chipOffset))
            {
                _chipRam.WriteByteAtOffset(chipOffset, value, grantedCycle);
                if (policy.Requester == AmigaBusRequester.Cpu)
                {
                    RememberCpuChipRamWrite(address, value, M68kOperandSize.Byte, grantedCycle);
                }

                return;
            }

            if (_realTimeClock != null && _realTimeClock.TryWriteByte(address, value))
            {
                return;
            }

            if (TryGetExpansionRamOffset(address, out var expansionOffset))
            {
                _expansionRam[expansionOffset] = value;
                return;
            }

            if (TryGetRealFastRamOffset(address, out var realFastOffset))
            {
                _realFastRam[realFastOffset] = value;
                return;
            }

            if (_rtgVram.TryWriteByte(address, value))
            {
                return;
            }

            if (address >= 0x00DFF000 && address < 0x00DFF200)
            {
                WriteCustomByte(policy.Requester, (ushort)(address - 0x00DFF000), value, grantedCycle);
                return;
            }

            if (TryGetCiaRegister(address, out var cia, out var ciaRegister))
            {
                cia.WriteRegister(ciaRegister, value, grantedCycle, _pendingCiaInterrupts);
                _hardwareScheduler.NotifyWorkScheduled(grantedCycle);
                if (cia == CiaA && ciaRegister == 0)
                {
                    UpdateCiaAPortAOutputSideEffects();
                }

                if (cia == CiaA && ciaRegister == 2)
                {
                    UpdateCiaAPortAOutputSideEffects();
                }

                if (cia == CiaB && ciaRegister is 1 or 3)
                {
                    Disk.WriteCiaBRegister(1, cia.ReadPortRegister(1, 0xFF), grantedCycle);
                }

                return;
            }

            if (_autoconfig.TryWriteByte(address, value))
            {
                return;
            }

            if (_a1200PlatformIo != null && A1200PlatformIo.ContainsAddress(address))
            {
                _a1200PlatformIo.WriteByte(address, value);
                return;
            }

            if (_autoconfig.TryWriteConfiguredByte(address, value))
            {
                return;
            }

            if (_mappedMemory.TryWriteMappedByte(address, value))
            {
                return;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteRawWord(uint address, ushort value, long grantedCycle)
            => WriteRawWord(address, value, grantedCycle, default(CpuWritePolicy));

        private void WriteRawWord(uint address, ushort value, long grantedCycle, AmigaBusRequester requester)
        {
            if (requester == AmigaBusRequester.Cpu)
            {
                WriteRawWord(address, value, grantedCycle, default(CpuWritePolicy));
                return;
            }

            if (requester == AmigaBusRequester.Host)
            {
                WriteRawWord(address, value, grantedCycle, default(HostWritePolicy));
                return;
            }

            WriteRawWord(address, value, grantedCycle, new RequesterWritePolicy(requester));
        }

        private void WriteRawWord<TPolicy>(
            uint address,
            ushort value,
            long grantedCycle,
            TPolicy policy)
            where TPolicy : struct, IBusWritePolicy
        {
            if (_autoconfig.TryWriteWord(address, value))
            {
                return;
            }

            if (address >= 0x00DFF000 && address + 1 < 0x00DFF200)
            {
                WriteCustomWord(policy.Requester, (ushort)(address - 0x00DFF000), value, grantedCycle);
                return;
            }

            if (TryGetChipRamOffset(address, out var chipOffset))
            {
                _chipRam.WriteWordAtOffset(chipOffset, value, grantedCycle);
                if (policy.Requester == AmigaBusRequester.Cpu)
                {
                    RememberCpuChipRamWrite(address, value, M68kOperandSize.Word, grantedCycle);
                }

                return;
            }

            if (_realTimeClock != null &&
                (AmigaRealTimeClock.ContainsAddress(address) || AmigaRealTimeClock.ContainsAddress(address + 1)))
            {
                WriteRawByte(address, (byte)(value >> 8), grantedCycle, policy);
                WriteRawByte(address + 1, (byte)value, grantedCycle, policy);
                return;
            }

            if (TryGetExpansionRamOffset(address, out var expansionOffset) &&
                expansionOffset + 1 < _expansionRam.Length)
            {
                _expansionRam[expansionOffset] = (byte)(value >> 8);
                _expansionRam[expansionOffset + 1] = (byte)value;
                return;
            }

            if (TryGetRealFastRamOffset(address, out var realFastOffset) &&
                realFastOffset + 1 < _realFastRam.Length)
            {
                _realFastRam[realFastOffset] = (byte)(value >> 8);
                _realFastRam[realFastOffset + 1] = (byte)value;
                return;
            }

            if (_rtgVram.IsAllocatedRange(address, 2))
            {
                _rtgVram.TryWriteByte(address, (byte)(value >> 8));
                _rtgVram.TryWriteByte(address + 1, (byte)value);
                return;
            }

            WriteRawByte(address, (byte)(value >> 8), grantedCycle, policy);
            WriteRawByte(address + 1, (byte)value, grantedCycle, policy);
        }

        private void WriteCustomSpaceWord<TPolicy>(
            TPolicy policy,
            uint address,
            ushort value,
            long grantedCycle)
            where TPolicy : struct, IBusWritePolicy
        {
            if (TryGetCustomRegisterWordOffset(address, out var offset))
            {
                WriteCustomWord(policy.Requester, offset, value, grantedCycle);
                return;
            }

            if (TryGetCustomRegisterByteOffset(address, out offset))
            {
                WriteCustomByte(policy.Requester, offset, (byte)(value >> 8), grantedCycle);
            }

            WriteRawByte(address + 1, (byte)value, grantedCycle, policy);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteRawLong(uint address, uint value, long firstWordCycle, long secondWordCycle)
            => WriteRawLong(address, value, firstWordCycle, secondWordCycle, default(CpuWritePolicy));

        private void WriteRawLong(uint address, uint value, long firstWordCycle, long secondWordCycle, AmigaBusRequester requester)
        {
            if (requester == AmigaBusRequester.Cpu)
            {
                WriteRawLong(address, value, firstWordCycle, secondWordCycle, default(CpuWritePolicy));
                return;
            }

            if (requester == AmigaBusRequester.Host)
            {
                WriteRawLong(address, value, firstWordCycle, secondWordCycle, default(HostWritePolicy));
                return;
            }

            WriteRawLong(address, value, firstWordCycle, secondWordCycle, new RequesterWritePolicy(requester));
        }

        private void WriteRawLong<TPolicy>(
            uint address,
            uint value,
            long firstWordCycle,
            long secondWordCycle,
            TPolicy policy)
            where TPolicy : struct, IBusWritePolicy
        {
            WriteRawWord(address, (ushort)(value >> 16), firstWordCycle, policy);
            WriteRawWord(address + 2, (ushort)value, secondWordCycle, policy);
        }

        private static long GetSecondWordCycle(AmigaBusAccessResult access)
        {
            if (access.Request.Size != AmigaBusAccessSize.Long)
            {
                return access.GrantedCycle;
            }

            var nextSlotCycle = access.GrantedCycle +
                (access.Request.Requester == AmigaBusRequester.Cpu
                    ? 2 * AgnusChipSlotScheduler.SlotCycles
                    : AgnusChipSlotScheduler.SlotCycles);
            return access.CompletedCycle >= nextSlotCycle ? nextSlotCycle : access.CompletedCycle;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AdvanceCpuLongToNextCausalWordCycle(ref long cycle)
            => AdvanceCpuAccessToCausalBusHorizon(AmigaBusAccessTarget.ChipRam, ref cycle);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AdvanceCpuAccessToCausalBusHorizon(
            AmigaBusAccessTarget target,
            ref long cycle,
            AmigaBusAccessKind kind = AmigaBusAccessKind.CpuDataRead,
            bool allowAdjacentCopperPhase = false)
        {
            if (target is AmigaBusAccessTarget.ChipRam or AmigaBusAccessTarget.CustomRegisters &&
                cycle <= ExecutedChipBusHorizon)
            {
				var executedThrough = ExecutedChipBusHorizon;
				var causalTailSlots =
					!Display.UsesPhysicalCopperPipeline &&
					!allowAdjacentCopperPhase &&
					(_agnusBusExecutor.LastCopperGrantedCycle == executedThrough ||
					 (kind == AmigaBusAccessKind.CpuInstructionFetch &&
					  _chipDataBusLatchRequester == AmigaBusRequester.Copper &&
					  _chipDataBusLatchCycle == executedThrough))
                        ? 2
                        : 1;
                // An accepted physical OUT owns exactly one memory slot.
                // Its internal input phase cannot impose a second bus hold
                // on a CPU requesting the adjacent, otherwise free slot.
                cycle = executedThrough +
                    causalTailSlots * AgnusChipSlotScheduler.SlotCycles;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsCpuChipBusGrantOvertaken(
            AmigaBusAccessTarget target,
            long grantedCycle)
            => target is AmigaBusAccessTarget.ChipRam or AmigaBusAccessTarget.CustomRegisters &&
                grantedCycle <= ExecutedChipBusHorizon;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long GetCpuSecondWordCycle(
            AmigaBusAccessSize size,
            long grantedCycle,
            long completedCycle)
        {
            if (size != AmigaBusAccessSize.Long)
            {
                return grantedCycle;
            }

            var nextSlotCycle = grantedCycle + (2 * AgnusChipSlotScheduler.SlotCycles);
            return completedCycle >= nextSlotCycle ? nextSlotCycle : completedCycle;
        }

        internal uint GetCodePageGeneration(uint address)
        {
            if (TryGetChipRamOffset(address, out var chipOffset))
            {
                return _chipRam.GetCodePageGeneration(chipOffset);
            }

            if (TryGetExpansionRamOffset(address, out var expansionOffset))
            {
                return _expansionRam.GetCodePageGeneration(expansionOffset);
            }

            if (TryGetRealFastRamOffset(address, out var realFastOffset))
            {
                return _realFastRam.GetCodePageGeneration(realFastOffset);
            }

			if (_rtgVram.IsAllocatedRange(address, 1))
			{
				return _rtgVram.GetCodePageGeneration(address, CodeGenerationPageShift);
			}

            return 0;
        }

        internal bool CodeRangeGenerationMatches(uint address, int byteCount, uint startGeneration, uint endGeneration)
        {
            if (byteCount <= 0)
            {
                return true;
            }

            var endAddress = address + (uint)(byteCount - 1);
            return GetCodePageGeneration(address) == startGeneration &&
                GetCodePageGeneration(endAddress) == endGeneration;
        }


        private void ResetCiaAForHardwareReset()
        {
            CiaA.Reset(CiaAPortAResetLatch, CiaAPortAResetDataDirection);
            AudioFilterEnabled = (CiaA.ReadPortRegister(0, 0xFF) & CiaAPortAAudioFilterBit) == 0;
        }

        private void UpdateCiaAPortAOutputSideEffects()
        {
            var portA = CiaA.ReadPortRegister(0, 0xFF);
            AudioFilterEnabled = (portA & CiaAPortAAudioFilterBit) == 0;
            var overlayEnabled = (portA & CiaAPortAOverlayBit) != 0;
            if (_romOverlayEnabled != overlayEnabled)
            {
                _romOverlayEnabled = overlayEnabled;
                InvalidateInstructionFetchWindows();
                RebuildCpuBusBankTable();
            }
            else
            {
                _romOverlayEnabled = overlayEnabled;
            }
        }

        private void InvalidateInstructionFetchWindows()
        {
            var generation = _instructionFetchWindowGeneration[0] + 1u;
            _instructionFetchWindowGeneration[0] = generation == 0 ? 1u : generation;
        }

        private byte ApplyGamePortFireBits(byte value)
        {
            if (GamePort0FirePressed)
            {
                value = (byte)(value & ~0x40);
            }
            else
            {
                value = (byte)(value | 0x40);
            }

            if (GamePort1FirePressed)
            {
                value = (byte)(value & ~0x80);
            }
            else
            {
                value = (byte)(value | 0x80);
            }

            return value;
        }

        private bool TryReadGamePortCustomByte(ushort offset, out byte value)
        {
            switch (offset)
            {
                case 0x00A:
                    value = (byte)(ReadGamePortData(0) >> 8);
                    return true;
                case 0x00B:
                    value = (byte)ReadGamePortData(0);
                    return true;
                case 0x00C:
                    value = (byte)(ReadGamePortData(1) >> 8);
                    return true;
                case 0x00D:
                    value = (byte)ReadGamePortData(1);
                    return true;
                case 0x016:
                    value = (byte)(ReadPotGoData() >> 8);
                    return true;
                case 0x017:
                    value = (byte)ReadPotGoData();
                    return true;
                default:
                    value = 0;
                    return false;
            }
        }

        private ushort ReadGamePortData(int port)
        {
            var gamePort = _gamePorts[port];
            var value = (ushort)((gamePort.MouseYCounter << 8) | gamePort.MouseXCounter);
            if (gamePort.JoystickUp ||
                gamePort.JoystickDown ||
                gamePort.JoystickLeft ||
                gamePort.JoystickRight)
            {
                var horizontal = (gamePort.JoystickDown ^ gamePort.JoystickRight ? 0x0001 : 0x0000) |
                    (gamePort.JoystickRight ? 0x0002 : 0x0000);
                var vertical = (gamePort.JoystickUp ^ gamePort.JoystickLeft ? 0x0100 : 0x0000) |
                    (gamePort.JoystickLeft ? 0x0200 : 0x0000);
                value = (ushort)((value & ~0x0303) | horizontal | vertical);
            }

            return value;
        }

        private ushort ReadPotGoData()
        {
            var value = (ushort)0x5500;
            if (GamePort0SecondFirePressed)
            {
                value = (ushort)(value & ~0x0400);
            }

            if (GamePort1SecondFirePressed)
            {
                value = (ushort)(value & ~0x4000);
            }

            return value;
        }

        private GamePortState GetGamePort(int port)
        {
            if ((uint)port >= _gamePorts.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(port), port, "Game port must be 0 or 1.");
            }

            return _gamePorts[port];
        }

        private bool TryGetCiaRegister(uint address, out AmigaCia cia, out int register)
        {
            if (address >= 0x00BFE001 && address <= 0x00BFEF01 && (address & 0xFF) == 0x01)
            {
                cia = CiaA;
                register = (int)((address >> 8) & 0x0F);
                return true;
            }

            if (address >= 0x00BFD000 && address <= 0x00BFDF00 && (address & 0xFF) == 0x00)
            {
                cia = CiaB;
                register = (int)((address >> 8) & 0x0F);
                return true;
            }

            cia = null!;
            register = 0;
            return false;
        }

        private sealed class GamePortState
        {
            public byte MouseXCounter { get; set; }

            public byte MouseYCounter { get; set; }

            public bool JoystickUp { get; set; }

            public bool JoystickDown { get; set; }

            public bool JoystickLeft { get; set; }

            public bool JoystickRight { get; set; }

            public bool PrimaryFirePressed { get; set; }

            public bool SecondFirePressed { get; set; }

            public void Reset()
            {
                MouseXCounter = 0;
                MouseYCounter = 0;
                JoystickUp = false;
                JoystickDown = false;
                JoystickLeft = false;
                JoystickRight = false;
                PrimaryFirePressed = false;
                SecondFirePressed = false;
            }
        }
    }
}
