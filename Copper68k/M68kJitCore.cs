/*
 * Copyright (C) 2026 Ilkka Lehtoranta
 * SPDX-License-Identifier: MIT
 */

using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CopperFloat;

namespace Copper68k
{
    internal delegate IM68kCore M68kJitFallbackFactory(
        M68kCpuState state,
        M68kInstructionFrequencyMatrix instructionFrequency,
        M68kJitCpuModel cpuModel);

    internal enum M68040Move16CopyStrategy
    {
        Auto,
        UInt32,
        UInt64,
        Vector128,
        Fallback
    }

    internal sealed class M68kJitOptions
    {
        public M68kJitOptions(
            M68kJitCpuModel cpuModel,
            bool enableV2,
            bool enableV2Tier3,
            bool enableV2MemoryRead,
            bool enableV2BusAccess,
            bool enableV2FastRead,
            bool enableV2BusGraph,
            bool enableAsyncJit,
            bool enableAsyncJitSyncFallback,
            bool cacheFlushOnlyInvalidation,
            bool minimalCycleTiming,
            M68kJitFallbackFactory? fallbackFactory = null,
            M68040Move16CopyStrategy move16CopyStrategy = M68040Move16CopyStrategy.Auto,
            bool enableTraceAttribution = true,
            bool enableUncachedFastRamTraces = false)
        {
            CpuModel = cpuModel;
            EnableV2 = enableV2;
            EnableV2Tier3 = enableV2Tier3;
            EnableV2MemoryRead = enableV2MemoryRead;
            EnableV2BusAccess = enableV2BusAccess;
            EnableV2FastRead = enableV2FastRead;
            EnableV2BusGraph = enableV2BusGraph;
            EnableAsyncJit = enableAsyncJit;
            EnableAsyncJitSyncFallback = enableAsyncJitSyncFallback;
            CacheFlushOnlyInvalidation = cacheFlushOnlyInvalidation;
            MinimalCycleTiming = minimalCycleTiming;
            FallbackFactory = fallbackFactory;
            Move16CopyStrategy = move16CopyStrategy;
            EnableTraceAttribution = enableTraceAttribution;
            EnableUncachedFastRamTraces = enableUncachedFastRamTraces;
        }

        public M68kJitCpuModel CpuModel { get; }

        public bool EnableV2 { get; }

        public bool EnableV2Tier3 { get; }

        public bool EnableV2MemoryRead { get; }

        public bool EnableV2BusAccess { get; }

        public bool EnableV2FastRead { get; }

        public bool EnableV2BusGraph { get; }

        public bool EnableAsyncJit { get; }

        public bool EnableAsyncJitSyncFallback { get; }

        public bool CacheFlushOnlyInvalidation { get; }

        public bool MinimalCycleTiming { get; }

        public M68kJitFallbackFactory? FallbackFactory { get; }

        public M68040Move16CopyStrategy Move16CopyStrategy { get; }

        public bool EnableTraceAttribution { get; }

        public bool EnableUncachedFastRamTraces { get; }
    }

    internal sealed partial class M68kJitCore : IM68kBatchCore, IM68kInstructionFrequencyProvider, IM68000InterruptRecognition, IM68000PrefetchDiagnostics, IM68kJitDiagnostics
    {
        private const int CompileThreshold = 16;
        private const int MaxTraceInstructions = 64;
        private const int MaxTraceBytes = 256;
        private const int V2Tier0TraceInstructions = 32;
        private const int V2Tier0TraceBytes = 128;
        private const int V2Tier1TraceInstructions = 64;
        private const int V2Tier1TraceBytes = 256;
        private const int V2Tier2TraceInstructions = 96;
        private const int V2Tier2TraceBytes = 384;
        private const int V2Tier3TraceInstructions = 128;
        private const int V2Tier3TraceBytes = 512;
        private const int V2Tier1PromotionHits = 4096;
        private const int V2Tier2PromotionHits = 16384;
        private const int V2Tier3PromotionHits = 65536;
        private const int V2Tier1BranchExitPromotionExits = 512;
        private const int V2Tier2BranchExitPromotionExits = 2048;
        private const int V2Tier3BranchExitPromotionExits = 4096;
        private const int V2TierCeilingBranchExitLimitExits = 128;
        private const int V2UnsupportedGraphHoleDisableExits = 8;
        private const int V2ZeroInstructionExitDisableExits = 8;
        private const int V2DiagnosticTopCount = 5;
        private const int V2MaxExternalHandoffPrequeues = 4;
        private const int TraceInstructionKindPrefixStride = 5;
        private const int DirectInstructionPrefixOffset = 0;
        private const int HelperInstructionPrefixOffset = 1;
        private const int DirectCpuInstructionPrefixOffset = 2;
        private const int DirectMemoryInstructionPrefixOffset = 3;
        private const int SpecializedHelperInstructionPrefixOffset = 4;
        private const int AsyncCompileQueueCapacity = 1024;
        private const int BlacklistHits = 256;
        private const int CodeGenerationPageShift = 8;
        private const int CodeGenerationPageSize = 1 << CodeGenerationPageShift;
        private const uint M68040InstructionCacheEnable = 0x0000_8000;
        private const ushort LogicFlags = M68kCpuState.Negative |
            M68kCpuState.Zero |
            M68kCpuState.Overflow |
            M68kCpuState.Carry;
        private readonly IM68kBus _bus;
        private readonly IM68kJitBus? _jitBus;
        private readonly IM68kJitFastMemoryBus? _fastMemoryBus;
        private readonly IM68kJitTimedMemoryBus? _timedMemoryBus;
        private readonly IM68kJitDirectRamBus? _directRamBus;
        private readonly M68kJitDirectRamMap _directRamMap;
        private readonly byte[] _m68000DirectZeroWaitBankKinds = Array.Empty<byte>();
        private readonly int[] _m68000DirectZeroWaitBankOffsets = Array.Empty<int>();
        private readonly byte[] _m68000DirectZeroWaitMemory = Array.Empty<byte>();
        private readonly int _m68000DirectZeroWaitBankShift;
        private readonly int _m68000DirectZeroWaitBankMask;
        private readonly M68kJitHostAdapter? _amigaBus;
        private readonly IM68kPhysicalAddressMap? _physicalAddressMap;
        private readonly bool _hasStablePhysicalMapping;
        private readonly IM68kCore _fallback;
        private readonly IM68kJitFallbackFetchSynchronization? _fallbackFetchSynchronization;
        private readonly IM68000PipelineStateTransfer? _fallbackPipelineStateTransfer;
        private readonly IM68000BusCycleTiming? _m68000BusCycleTiming;
        private readonly IM68kInstructionFetchWindowBus? _instructionFetchWindowBus;
        private readonly IM68kDeferredCpuInstructionTiming? _deferredCpuInstructionTiming;
        private M68kInstructionFetchWindow _instructionFetchWindow = M68kInstructionFetchWindow.Empty;
        private readonly Func<uint, uint> _readPhysicalLongForM68040Mmu;
        private readonly M68kJitCpuModel _cpuModel;
        private readonly ushort _architecturalTraceMask;
        private readonly bool _cacheFlushOnlyInvalidation;
        private readonly bool _uncachedFastRamTraces;
        private bool _uncachedCodeChanged;
        private bool _guardedBatchMustExit;
        private readonly bool _minimalCycleTiming;
        private readonly bool _v2Enabled;
        private readonly bool _v2Tier3Enabled;
        private readonly bool _v2MemoryReadEnabled;
        private readonly bool _v2BusAccessEnabled;
        private readonly bool _v2FastReadEnabled;
        private readonly bool _v2BusGraphEnabled;
        private readonly bool _asyncJitEnabled;
        private readonly bool _asyncJitSyncFallbackEnabled;
        private readonly bool _requiresExactM68000PipelineFallback;
        private readonly M68040Move16CopyStrategy _m68040Move16CopyStrategy;
        private readonly M68kAsyncJitCompiler? _asyncCompiler;
        private readonly M68kInstructionFrequencyMatrix _instructionFrequency = new M68kInstructionFrequencyMatrix();
        private DivideTimingCache _divideTimingCache;
        private readonly Dictionary<uint, TraceEntry> _traces = new Dictionary<uint, TraceEntry>();
        private readonly Dictionary<uint, HashSet<uint>> _traceRootsByPage = new Dictionary<uint, HashSet<uint>>();
        private readonly Dictionary<uint, int> _hotCounters = new Dictionary<uint, int>();
        private readonly Dictionary<uint, int> _blacklist = new Dictionary<uint, int>();
        private readonly Dictionary<uint, int> _v2TraceHits = new Dictionary<uint, int>();
        private readonly Dictionary<uint, int> _v2TraceBranchExits = new Dictionary<uint, int>();
        private readonly Dictionary<uint, int> _v2UnsupportedGraphHoleExits = new Dictionary<uint, int>();
        private readonly Dictionary<uint, int> _v2ZeroInstructionExits = new Dictionary<uint, int>();
        private readonly Dictionary<uint, int> _v2BlockedPromotionTiers = new Dictionary<uint, int>();
        private readonly Dictionary<uint, int> _v2HandoffQueuePressures = new Dictionary<uint, int>();
        private readonly HashSet<uint> _v2BranchPressureLimitedRoots = new HashSet<uint>();
        private readonly HashSet<ulong> _v2BranchPressureLimitedTargets = new HashSet<ulong>();
        private readonly HashSet<uint> _v2BranchPressureQueuedTargets = new HashSet<uint>();
        private readonly HashSet<uint> _v2DisabledRoots = new HashSet<uint>();
        private readonly Dictionary<uint, string> _v2DisabledRootReasons = new Dictionary<uint, string>();
        private readonly Dictionary<string, long> _v2UnsupportedOperationCauses = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _v2UnsupportedEaCauses = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _v2GraphHoleCauses = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _v2TraceHandoffBlockCauses = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _v2TraceHandoffFailureCauses = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _v2BranchPressureLimitCauses = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _v2BranchPressureTargetStates = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _pureTraceBatchLengthBuckets = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _pureTraceBatchWakeSources = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _v2BusAccessBatchLengthBuckets = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _v2BusAccessBatchWakeSources = new Dictionary<string, long>();
        private readonly Dictionary<M68kJitFallbackReason, long> _fallbackReasonCauses = new Dictionary<M68kJitFallbackReason, long>();
        private readonly Dictionary<M68kJitFallbackInstructionKey, long> _fallbackInstructionCauses = new Dictionary<M68kJitFallbackInstructionKey, long>();
        private readonly Dictionary<M68kJitFallbackRootKey, long> _fallbackRootCauses = new Dictionary<M68kJitFallbackRootKey, long>();
        private readonly Dictionary<ulong, string> _fallbackInstructionCauseCache = new Dictionary<ulong, string>();
        private readonly HashSet<ulong> _v2HandoffTraceCache = new HashSet<ulong>();
        private readonly Dictionary<ulong, V2HandoffBlockCacheEntry> _v2HandoffBlockCache = new Dictionary<ulong, V2HandoffBlockCacheEntry>();
        private M68kJitFallbackReason _pendingFallbackReason;
        private bool _v2PendingOutOfBlockBranch;
#pragma warning disable CS0649 // Written by generated code when a branch exits.
        private uint _v2PendingOutOfBlockBranchRoot;
        private uint _v2PendingOutOfBlockBranchTarget;
        private uint _v2PendingOutOfBlockBranchCodeStart;
        private int _v2PendingOutOfBlockBranchByteLength;
        private bool _v2PendingOutOfBlockBranchIsFallthrough;
#pragma warning restore CS0649
        private bool _disposed;
        private bool _subscribedToWriteInvalidation;
        private int _directPseudoFastAccessCount;
        private ulong _directPseudoFastLongAccessBits;
        private readonly long[] _directPseudoFastRequestedCycles = new long[64];
        private bool _directRamWritePending;
        private uint _directRamWriteStart;
        private uint _directRamWriteEnd;
        private bool _fallbackFetchSynchronized;
        private uint _fallbackExpectedProgramCounter;
        private int _asyncCompileEpoch;
        private static readonly MethodInfo CheckV2ConditionMethod =
            typeof(M68kJitCore).GetMethod(nameof(CheckV2Condition), BindingFlags.Static | BindingFlags.NonPublic) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(CheckV2Condition));
        private static readonly MethodInfo CheckV2ConditionFromPendingFlagsMethod =
            typeof(M68kJitCore).GetMethod(nameof(CheckV2ConditionFromPendingFlags), BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(CheckV2ConditionFromPendingFlags));
        private static readonly MethodInfo ShiftV2RegisterMethod =
            typeof(M68kIntegerSemantics).GetMethod(
                nameof(M68kIntegerSemantics.ShiftRegister),
                BindingFlags.Static | BindingFlags.NonPublic) ??
            throw new MissingMethodException(typeof(M68kIntegerSemantics).FullName, nameof(M68kIntegerSemantics.ShiftRegister));
        private static readonly MethodInfo DivideV2RegisterMethod =
            typeof(M68kIntegerSemantics).GetMethod(
                nameof(M68kIntegerSemantics.DivideRegister),
                BindingFlags.Static | BindingFlags.NonPublic) ??
            throw new MissingMethodException(
                typeof(M68kIntegerSemantics).FullName,
                nameof(M68kIntegerSemantics.DivideRegister));
        private static readonly MethodInfo NegxMethod =
            typeof(M68kIntegerSemantics).GetMethod(
                nameof(M68kIntegerSemantics.Negx),
                BindingFlags.Static | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(uint), typeof(int), typeof(int) },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kIntegerSemantics).FullName, nameof(M68kIntegerSemantics.Negx));
        private static readonly MethodInfo GetMultiplyCoreCyclesMethod =
            typeof(M68kJitCore).GetMethod(nameof(GetMultiplyCoreCycles), BindingFlags.Static | BindingFlags.NonPublic) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(GetMultiplyCoreCycles));
        private static readonly MethodInfo GetDivideCoreCyclesMethod =
            typeof(M68kJitCore).GetMethod(nameof(GetDivideCoreCycles), BindingFlags.Static | BindingFlags.NonPublic) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(GetDivideCoreCycles));
        private static readonly MethodInfo GetCachedDivideCoreCyclesMethod =
            RequiredV2MemoryHelper(nameof(GetCachedDivideCoreCycles), typeof(uint), typeof(ushort), typeof(bool));
        private static readonly MethodInfo GetBitOperationCyclesMethod =
            typeof(M68kJitCore).GetMethod(
                nameof(GetBitOperationCycles),
                BindingFlags.Static | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(bool), typeof(int), typeof(int), typeof(uint), typeof(bool) },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(GetBitOperationCycles));
        private static readonly MethodInfo AddBcdByteMethod =
            typeof(M68kIntegerSemantics).GetMethod(
                nameof(M68kIntegerSemantics.AddBcdByte),
                BindingFlags.Static | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(byte), typeof(byte), typeof(int), typeof(bool).MakeByRefType() },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kIntegerSemantics).FullName, nameof(M68kIntegerSemantics.AddBcdByte));
        private static readonly MethodInfo AddBcdByteWithOverflowMethod =
            typeof(M68kIntegerSemantics).GetMethod(
                nameof(M68kIntegerSemantics.AddBcdByte),
                BindingFlags.Static | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(byte), typeof(byte), typeof(int), typeof(bool).MakeByRefType(), typeof(bool).MakeByRefType() },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kIntegerSemantics).FullName, nameof(M68kIntegerSemantics.AddBcdByte));
        private static readonly MethodInfo SubtractBcdByteMethod =
            typeof(M68kIntegerSemantics).GetMethod(
                nameof(M68kIntegerSemantics.SubtractBcdByte),
                BindingFlags.Static | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(byte), typeof(byte), typeof(int), typeof(bool).MakeByRefType() },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kIntegerSemantics).FullName, nameof(M68kIntegerSemantics.SubtractBcdByte));
        private static readonly MethodInfo SubtractBcdByteWithOverflowMethod =
            typeof(M68kIntegerSemantics).GetMethod(
                nameof(M68kIntegerSemantics.SubtractBcdByte),
                BindingFlags.Static | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(byte), typeof(byte), typeof(int), typeof(bool).MakeByRefType(), typeof(bool).MakeByRefType() },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kIntegerSemantics).FullName, nameof(M68kIntegerSemantics.SubtractBcdByte));
        private static readonly MethodInfo ReadMemoryValueForV2BatchMethod =
            typeof(M68kJitCore).GetMethod(
                nameof(ReadMemoryValueForV2Batch),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(uint), typeof(M68kOperandSize) },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(ReadMemoryValueForV2Batch));
        private static readonly MethodInfo ReadMemoryValueForV2BatchSlowMethod =
            typeof(M68kJitCore).GetMethod(
                nameof(ReadMemoryValueForV2BatchSlow),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(uint), typeof(M68kOperandSize) },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(ReadMemoryValueForV2BatchSlow));
        private static readonly MethodInfo ReadMemoryValueForV2BatchSlowRefMethod =
            typeof(M68kJitCore).GetMethod(
                nameof(ReadMemoryValueForV2BatchSlowRef),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(long).MakeByRefType(), typeof(uint), typeof(M68kOperandSize) },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(ReadMemoryValueForV2BatchSlowRef));
        private static readonly MethodInfo ReadM68000MemoryValueForV2BatchSlowRefByteMethod =
            RequiredV2MemoryHelper(
                nameof(ReadM68000MemoryValueForV2BatchSlowRefByte),
                typeof(long).MakeByRefType(),
                typeof(uint));
        private static readonly MethodInfo ReadM68000MemoryValueForV2BatchSlowRefWordMethod =
            RequiredV2MemoryHelper(
                nameof(ReadM68000MemoryValueForV2BatchSlowRefWord),
                typeof(long).MakeByRefType(),
                typeof(uint));
        private static readonly MethodInfo ReadM68000MemoryValueForV2BatchSlowRefLongMethod =
            RequiredV2MemoryHelper(
                nameof(ReadM68000MemoryValueForV2BatchSlowRefLong),
                typeof(long).MakeByRefType(),
                typeof(uint));
        private static readonly MethodInfo WriteMemoryValueForV2BatchMethod =
            typeof(M68kJitCore).GetMethod(
                nameof(WriteMemoryValueForV2Batch),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(uint), typeof(uint), typeof(M68kOperandSize) },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(WriteMemoryValueForV2Batch));
        private static readonly MethodInfo WriteMemoryValueForV2BatchSlowRefMethod =
            typeof(M68kJitCore).GetMethod(
                nameof(WriteMemoryValueForV2BatchSlowRef),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(long).MakeByRefType(), typeof(uint), typeof(uint), typeof(M68kOperandSize) },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(WriteMemoryValueForV2BatchSlowRef));
        private static readonly MethodInfo WriteM68000MemoryValueForV2BatchSlowRefByteMethod =
            RequiredV2MemoryHelper(
                nameof(WriteM68000MemoryValueForV2BatchSlowRefByte),
                typeof(long).MakeByRefType(),
                typeof(uint),
                typeof(uint));
        private static readonly MethodInfo WriteM68000MemoryValueForV2BatchSlowRefWordMethod =
            RequiredV2MemoryHelper(
                nameof(WriteM68000MemoryValueForV2BatchSlowRefWord),
                typeof(long).MakeByRefType(),
                typeof(uint),
                typeof(uint));
        private static readonly MethodInfo WriteM68000MemoryValueForV2BatchSlowRefLongMethod =
            RequiredV2MemoryHelper(
                nameof(WriteM68000MemoryValueForV2BatchSlowRefLong),
                typeof(long).MakeByRefType(),
                typeof(uint),
                typeof(uint));
        private static readonly MethodInfo PullLongMethod =
            typeof(M68kJitCore).GetMethod(nameof(PullLong), BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(PullLong));
        private static readonly MethodInfo TryReadUncachedLeafReturnMethod =
            RequiredV2MemoryHelper(nameof(TryReadUncachedLeafReturn), typeof(uint), typeof(uint), typeof(uint).MakeByRefType());
        private static readonly MethodInfo TryPushZeroWaitReturnMethod =
            RequiredV2MemoryHelper(nameof(TryPushZeroWaitReturn), typeof(uint), typeof(uint));
        private static readonly MethodInfo TryPullZeroWaitReturnMethod =
            RequiredV2MemoryHelper(nameof(TryPullZeroWaitReturn), typeof(uint), typeof(uint).MakeByRefType());
        private static readonly MethodInfo TryPushM68000ZeroWaitReturnMethod =
            RequiredV2MemoryHelper(nameof(TryPushM68000ZeroWaitReturn), typeof(uint), typeof(uint), typeof(uint), typeof(int));
        private static readonly MethodInfo TryPullM68000ZeroWaitReturnMethod =
            RequiredV2MemoryHelper(nameof(TryPullM68000ZeroWaitReturn), typeof(uint), typeof(uint).MakeByRefType());
        private static readonly MethodInfo PushBranchReturnAddressMethod =
            RequiredV2MemoryHelper(nameof(PushBranchReturnAddress), typeof(uint), typeof(uint));
        private static readonly MethodInfo ExecuteCompiledJumpToMethod =
            RequiredV2MemoryHelper(nameof(ExecuteCompiledJumpTo), typeof(uint), typeof(bool), typeof(int), typeof(bool));
        private static readonly MethodInfo ExecuteV2DivideByZeroMethod =
            typeof(M68kJitCore).GetMethod(nameof(ExecuteV2DivideByZero), BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(ExecuteV2DivideByZero));
        private static readonly MethodInfo BeginCompiledInstructionCycleFloorMethod =
            typeof(M68kJitCore).GetMethod(nameof(BeginCompiledInstructionCycleFloor), BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(BeginCompiledInstructionCycleFloor));
        private static readonly MethodInfo ExecuteCompiledMovemForV2BatchMethod =
            typeof(M68kJitCore).GetMethod(
                nameof(ExecuteCompiledMovemForV2Batch),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                new[]
                {
                    typeof(int),
                    typeof(int),
                    typeof(uint),
                    typeof(ushort),
                    typeof(ushort),
                    typeof(int),
                    typeof(ushort),
                    typeof(int)
                },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(ExecuteCompiledMovemForV2Batch));
        private static readonly MethodInfo ExecuteStatusImmediateForV2BatchMethod =
            typeof(M68kJitCore).GetMethod(
                nameof(ExecuteCompiledStatusImmediate),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(int), typeof(uint) },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(ExecuteCompiledStatusImmediate));
        private static readonly MethodInfo ExecuteMoveToStatusForV2BatchMethod =
            typeof(M68kJitCore).GetMethod(
                nameof(ExecuteCompiledMoveToStatus),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                new[]
                {
                    typeof(int),
                    typeof(int),
                    typeof(int),
                    typeof(uint),
                    typeof(ushort),
                    typeof(ushort),
                    typeof(uint)
                },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(ExecuteCompiledMoveToStatus));
        private static readonly MethodInfo ExecuteM68040FpuForV2BatchMethod =
            typeof(M68kJitCore).GetMethod(
                nameof(ExecuteCompiledM68040Fpu),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                new[]
                {
                    typeof(int),
                    typeof(int),
                    typeof(int),
                    typeof(uint),
                    typeof(ushort),
                    typeof(ushort),
                    typeof(uint),
                    typeof(int),
                    typeof(int),
                    typeof(uint),
                    typeof(ushort),
                    typeof(ushort),
                    typeof(uint),
                    typeof(int),
                    typeof(int),
                    typeof(int),
                    typeof(int),
                    typeof(ushort)
                },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(ExecuteCompiledM68040Fpu));
        private static readonly MethodInfo ExecuteM68040FallbackForV2BatchMethod =
            typeof(M68kJitCore).GetMethod(
                nameof(ExecuteCompiledM68040Fallback),
                BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(ExecuteCompiledM68040Fallback));
        private static readonly MethodInfo ExecuteM68040Move16ForV2BatchMethod =
            typeof(M68kJitCore).GetMethod(
                nameof(ExecuteCompiledM68040Move16),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(uint), typeof(int), typeof(int) },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(ExecuteCompiledM68040Move16));
        private static readonly MethodInfo ExecutePeaForV2BatchMethod =
            typeof(M68kJitCore).GetMethod(
                nameof(ExecuteCompiledPea),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(int), typeof(int), typeof(uint), typeof(ushort), typeof(ushort) },
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(ExecuteCompiledPea));
        private static readonly FieldInfo FastMemoryBusField =
            typeof(M68kJitCore).GetField(nameof(_fastMemoryBus), BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_fastMemoryBus));
        private static readonly FieldInfo DirectRamBusField =
            typeof(M68kJitCore).GetField(nameof(_directRamBus), BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_directRamBus));
        private static readonly FieldInfo M68000DirectZeroWaitBankKindsField =
            typeof(M68kJitCore).GetField(nameof(_m68000DirectZeroWaitBankKinds), BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_m68000DirectZeroWaitBankKinds));
        private static readonly FieldInfo M68000DirectZeroWaitBankOffsetsField =
            typeof(M68kJitCore).GetField(nameof(_m68000DirectZeroWaitBankOffsets), BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_m68000DirectZeroWaitBankOffsets));
        private static readonly FieldInfo M68000DirectZeroWaitMemoryField =
            typeof(M68kJitCore).GetField(nameof(_m68000DirectZeroWaitMemory), BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_m68000DirectZeroWaitMemory));
        private static readonly FieldInfo M68000DirectZeroWaitBankShiftField =
            typeof(M68kJitCore).GetField(nameof(_m68000DirectZeroWaitBankShift), BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_m68000DirectZeroWaitBankShift));
        private static readonly FieldInfo M68000DirectZeroWaitBankMaskField =
            typeof(M68kJitCore).GetField(nameof(_m68000DirectZeroWaitBankMask), BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_m68000DirectZeroWaitBankMask));
        private static readonly MethodInfo TryReadJitZeroWaitMemoryMethod =
            typeof(IM68kJitFastMemoryBus).GetMethod(nameof(IM68kJitFastMemoryBus.TryReadJitZeroWaitMemory)) ??
            throw new MissingMethodException(typeof(IM68kJitFastMemoryBus).FullName, nameof(IM68kJitFastMemoryBus.TryReadJitZeroWaitMemory));
        private static readonly MethodInfo TryWriteJitZeroWaitMemoryMethod =
            typeof(IM68kJitFastMemoryBus).GetMethod(nameof(IM68kJitFastMemoryBus.TryWriteJitZeroWaitMemory)) ??
            throw new MissingMethodException(typeof(IM68kJitFastMemoryBus).FullName, nameof(IM68kJitFastMemoryBus.TryWriteJitZeroWaitMemory));
        private static readonly MethodInfo TryGetJitZeroWaitReadMemoryMethod =
            typeof(IM68kJitFastMemoryBus).GetMethod(nameof(IM68kJitFastMemoryBus.TryGetJitZeroWaitReadMemory)) ??
            throw new MissingMethodException(typeof(IM68kJitFastMemoryBus).FullName, nameof(IM68kJitFastMemoryBus.TryGetJitZeroWaitReadMemory));
        private static readonly MethodInfo TryGetJitZeroWaitWriteMemoryMethod =
            typeof(IM68kJitFastMemoryBus).GetMethod(nameof(IM68kJitFastMemoryBus.TryGetJitZeroWaitWriteMemory)) ??
            throw new MissingMethodException(typeof(IM68kJitFastMemoryBus).FullName, nameof(IM68kJitFastMemoryBus.TryGetJitZeroWaitWriteMemory));
        private static readonly MethodInfo CompleteJitZeroWaitWriteMethod =
            typeof(IM68kJitFastMemoryBus).GetMethod(nameof(IM68kJitFastMemoryBus.CompleteJitZeroWaitWrite)) ??
            throw new MissingMethodException(typeof(IM68kJitFastMemoryBus).FullName, nameof(IM68kJitFastMemoryBus.CompleteJitZeroWaitWrite));
        private static readonly MethodInfo CompleteJitDirectRamWriteMethod =
            typeof(IM68kJitDirectRamBus).GetMethod(nameof(IM68kJitDirectRamBus.CompleteJitDirectRamWrite)) ??
            throw new MissingMethodException(typeof(IM68kJitDirectRamBus).FullName, nameof(IM68kJitDirectRamBus.CompleteJitDirectRamWrite));
        private static readonly MethodInfo TryReadM68040DirectRamByteMethod =
            RequiredV2MemoryHelper(
                nameof(TryReadM68040DirectRamByte),
                typeof(long).MakeByRefType(),
                typeof(uint),
                typeof(uint).MakeByRefType());
        private static readonly MethodInfo TryReadM68040DirectRamWordMethod =
            RequiredV2MemoryHelper(
                nameof(TryReadM68040DirectRamWord),
                typeof(long).MakeByRefType(),
                typeof(uint),
                typeof(uint).MakeByRefType());
        private static readonly MethodInfo TryReadM68040DirectRamLongMethod =
            RequiredV2MemoryHelper(
                nameof(TryReadM68040DirectRamLong),
                typeof(long).MakeByRefType(),
                typeof(uint),
                typeof(uint).MakeByRefType());
        private static readonly MethodInfo TryWriteM68040DirectRamByteMethod =
            RequiredV2MemoryHelper(
                nameof(TryWriteM68040DirectRamByte),
                typeof(long).MakeByRefType(),
                typeof(uint),
                typeof(uint));
        private static readonly MethodInfo TryWriteM68040DirectRamWordMethod =
            RequiredV2MemoryHelper(
                nameof(TryWriteM68040DirectRamWord),
                typeof(long).MakeByRefType(),
                typeof(uint),
                typeof(uint));
        private static readonly MethodInfo TryWriteM68040DirectRamLongMethod =
            RequiredV2MemoryHelper(
                nameof(TryWriteM68040DirectRamLong),
                typeof(long).MakeByRefType(),
                typeof(uint),
                typeof(uint));
        private static readonly MethodInfo FlushM68040DirectRamWorkRefMethod =
            RequiredV2MemoryHelper(
                nameof(FlushM68040DirectRamWork),
                typeof(long).MakeByRefType());

        private static MethodInfo RequiredV2MemoryHelper(string name, params Type[] parameterTypes)
            => typeof(M68kJitCore).GetMethod(
                name,
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                parameterTypes,
                modifiers: null) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, name);

        private static readonly MethodInfo CanBypassM68040DataTranslationMethod =
            typeof(M68kJitCore).GetMethod(nameof(CanBypassM68040DataTranslation), BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(CanBypassM68040DataTranslation));
        private M68kJitCounters _counters;
        private long _compiledInstructionPreviousCycle;
        private bool _compiledInstructionCycleFloorActive;
        private bool _compiledM68040FpuExceptionPending;
        private long _classicCompiledCpuBusCycle;
        private bool _classicCompiledBusSynchronized;
        private bool _classicCompiledTimingActive;
        private bool _classicCompiledPrefetchHandled;
        private M68000PipelineState _m68000PipelineState;
        private bool _m68000PipelineStateValid;
        private bool _compiledM68000PipelineActive;
        private M68000MicrosequenceDescriptor _compiledM68000Microsequence;
        private M68kInstructionFetchPublicationContext _compiledM68000PublicationContext;

        public M68kJitCore(IM68kBus bus)
            : this(
                bus,
                IsV2EnabledByDefault(),
                IsV2Tier3EnabledByDefault(),
                IsV2MemoryReadEnabledByDefault(),
                IsV2BusAccessEnabledByDefault(),
                IsV2FastReadEnabledByDefault(),
                IsV2BusGraphEnabledByDefault())
        {
        }

        internal M68kJitCore(
            IM68kBus bus,
            bool enableV2,
            bool enableV2Tier3 = false,
            bool enableV2MemoryRead = false,
            bool enableV2BusAccess = true,
            bool enableV2FastRead = false,
            bool enableV2BusGraph = true,
            M68kJitFallbackFactory? fallbackFactory = null)
            : this(
                bus,
                new M68kJitOptions(
                    M68kJitCpuModel.M68000,
                    enableV2,
                    enableV2Tier3,
                    enableV2MemoryRead,
                    enableV2BusAccess,
                    enableV2FastRead,
                    enableV2BusGraph,
                    IsAsyncJitEnabledByDefault(),
                    IsAsyncJitSyncFallbackEnabledByDefault(),
                    cacheFlushOnlyInvalidation: false,
                    minimalCycleTiming: false,
                    fallbackFactory))
        {
        }

        internal static M68kJitCore CreateM68000(IM68kBus bus, M68kJitFallbackFactory? fallbackFactory = null)
            => new M68kJitCore(
                bus,
                new M68kJitOptions(
                    M68kJitCpuModel.M68000,
                    IsV2EnabledByDefault(),
                    IsV2Tier3EnabledByDefault(),
                    IsV2MemoryReadEnabledByDefault(),
                    IsV2BusAccessEnabledByDefault(),
                    IsV2FastReadEnabledByDefault(),
                    IsV2BusGraphEnabledByDefault(),
                    IsAsyncJitEnabledByDefault(),
                    IsAsyncJitSyncFallbackEnabledByDefault(),
                    cacheFlushOnlyInvalidation: false,
                    minimalCycleTiming: false,
                    fallbackFactory));

        internal static M68kJitCore CreateM68000PureGraphTier(IM68kBus bus, M68kJitFallbackFactory? fallbackFactory = null)
            => new M68kJitCore(
                bus,
                new M68kJitOptions(
                    M68kJitCpuModel.M68000,
                    enableV2: true,
                    enableV2Tier3: false,
                    enableV2MemoryRead: false,
                    enableV2BusAccess: false,
                    enableV2FastRead: false,
                    enableV2BusGraph: false,
                    enableAsyncJit: true,
                    enableAsyncJitSyncFallback: true,
                    cacheFlushOnlyInvalidation: false,
                    minimalCycleTiming: false,
                    fallbackFactory));

        internal static M68kJitCore CreateM68040(IM68kBus bus, bool enableUncachedFastRamTraces = false)
            => new M68kJitCore(
                bus,
                new M68kJitOptions(
                    M68kJitCpuModel.M68040,
                    enableV2: true,
                    enableV2Tier3: true,
                    enableV2MemoryRead: true,
                    enableV2BusAccess: true,
                    enableV2FastRead: true,
                    enableV2BusGraph: true,
                    enableAsyncJit: true,
                    enableAsyncJitSyncFallback: true,
                    cacheFlushOnlyInvalidation: true,
                    minimalCycleTiming: true,
                    enableTraceAttribution: IsFeatureEnabledByDefault(
                        "COPPER_M68K_JIT_TRACE_ATTRIBUTION", defaultValue: false),
                    enableUncachedFastRamTraces: enableUncachedFastRamTraces));

        internal static M68kJitCore CreateM68040ForTesting(
            IM68kBus bus,
            bool enableV2,
            M68040Move16CopyStrategy move16CopyStrategy = M68040Move16CopyStrategy.Auto,
            bool enableUncachedFastRamTraces = false)
            => new M68kJitCore(
                bus,
                new M68kJitOptions(
                    M68kJitCpuModel.M68040,
                    enableV2,
                    enableV2Tier3: enableV2,
                    enableV2MemoryRead: enableV2,
                    enableV2BusAccess: enableV2,
                    enableV2FastRead: enableV2,
                    enableV2BusGraph: enableV2,
                    enableAsyncJit: false,
                    enableAsyncJitSyncFallback: false,
                    cacheFlushOnlyInvalidation: true,
                    minimalCycleTiming: true,
                    move16CopyStrategy: move16CopyStrategy,
                    enableUncachedFastRamTraces: enableUncachedFastRamTraces));

        private M68kJitCore(IM68kBus bus, M68kJitOptions options)
        {
            _bus = bus ?? throw new ArgumentNullException(nameof(bus));
            ArgumentNullException.ThrowIfNull(options);
            _jitBus = bus as IM68kJitBus;
            _fastMemoryBus = bus as IM68kJitFastMemoryBus;
            _timedMemoryBus = bus as IM68kJitTimedMemoryBus;
            var directRamEnabled = options.CpuModel switch
            {
                M68kJitCpuModel.M68000 => IsFeatureEnabledByDefault(
                    "COPPER_M68K_JIT_000_DIRECT_ZERO_WAIT_RAM",
                    defaultValue: true),
                M68kJitCpuModel.M68040 => IsFeatureEnabledByDefault(
                    "COPPER_M68K_JIT_040_DIRECT_RAM",
                    defaultValue: true),
                _ => false
            };
            _directRamBus = directRamEnabled ? bus as IM68kJitDirectRamBus : null;
            if (_directRamBus != null &&
                _directRamBus.TryGetJitDirectRamMap(out var directRamMap) &&
                directRamMap.IsValid)
            {
                _directRamMap = directRamMap;
                if (options.CpuModel == M68kJitCpuModel.M68000 &&
                    directRamMap.RealFastIsZeroWait &&
                    directRamMap.BankShift < 31)
                {
                    _m68000DirectZeroWaitBankKinds = directRamMap.BankKinds;
                    _m68000DirectZeroWaitBankOffsets = directRamMap.BankOffsets;
                    _m68000DirectZeroWaitMemory = directRamMap.RealFastMemory;
                    _m68000DirectZeroWaitBankShift = directRamMap.BankShift;
                    _m68000DirectZeroWaitBankMask = (1 << directRamMap.BankShift) - 1;
                }
            }
            _amigaBus = _jitBus == null
                ? null
                : new M68kJitHostAdapter(
                    bus,
                    _jitBus,
                    _fastMemoryBus,
                    _timedMemoryBus,
                    options.CpuModel == M68kJitCpuModel.M68040,
                    options.CpuModel == M68kJitCpuModel.M68000);
            _physicalAddressMap = bus as IM68kPhysicalAddressMap;
            // A map without this contract can reject the next transfer.
            // Speculative checks must leave that rejection for its actual bus cycle.
            _hasStablePhysicalMapping =
                _physicalAddressMap is null or IM68kStablePhysicalAddressMap or IM68kFixedPhysicalAddressMap;
            _readPhysicalLongForM68040Mmu = ReadPhysicalLongForM68040Mmu;
            _cpuModel = options.CpuModel;
            _architecturalTraceMask = _cpuModel == M68kJitCpuModel.M68040 ? (ushort)0xc000 : M68kCpuState.Trace;
            _cacheFlushOnlyInvalidation = options.CacheFlushOnlyInvalidation;
            // Deferred direct writes do not publish until the batch retires.
            _uncachedFastRamTraces = options.EnableUncachedFastRamTraces && options.EnableV2 &&
                _directRamBus == null && bus is IM68kCodeReader;
            _canPromoteFastRamLoops = _cpuModel == M68kJitCpuModel.M68040 && options.EnableV2BusAccess &&
                _uncachedFastRamTraces && _hasStablePhysicalMapping && _fastMemoryBus?.CanBindUnwatchedFastRam == true;
            _minimalCycleTiming = options.MinimalCycleTiming;
            _v2Enabled = options.EnableV2;
            _v2Tier3Enabled = options.EnableV2Tier3;
            _v2MemoryReadEnabled = options.EnableV2MemoryRead;
            _v2BusAccessEnabled = options.EnableV2BusAccess;
            _v2FastReadEnabled = options.EnableV2FastRead;
            _v2BusGraphEnabled = options.EnableV2BusGraph;
            _asyncJitEnabled = options.EnableAsyncJit;
            _asyncJitSyncFallbackEnabled = options.EnableAsyncJitSyncFallback;
            _m68040Move16CopyStrategy = ResolveM68040Move16CopyStrategy(options.Move16CopyStrategy);
            State = new M68kCpuState();
            FallbackAttributionEnabled = IsFallbackAttributionEnabledByDefault();
            TraceAttributionEnabled = options.EnableTraceAttribution;
            _fallback = options.FallbackFactory?.Invoke(State, _instructionFrequency, _cpuModel) ??
                CreateFallback(bus, State, _instructionFrequency, _cpuModel);
            _fallbackFetchSynchronization = _cpuModel == M68kJitCpuModel.M68000
                ? _fallback as IM68kJitFallbackFetchSynchronization
                : null;
            _fallbackPipelineStateTransfer = _cpuModel == M68kJitCpuModel.M68000
                ? _fallback as IM68000PipelineStateTransfer
                : null;
            _m68000BusCycleTiming = _cpuModel == M68kJitCpuModel.M68000
                ? bus as IM68000BusCycleTiming
                : null;
            _instructionFetchWindowBus = _cpuModel == M68kJitCpuModel.M68000
                ? bus as IM68kInstructionFetchWindowBus
                : null;
            _deferredCpuInstructionTiming = _cpuModel == M68kJitCpuModel.M68000
                ? bus as IM68kDeferredCpuInstructionTiming
                : null;
            _requiresExactM68000PipelineFallback =
                _cpuModel == M68kJitCpuModel.M68000 &&
                bus is IM68000BusCycleTiming { RequiresExactM68000PipelineFallback: true };
            if (_asyncJitEnabled)
            {
                _asyncCompiler = new M68kAsyncJitCompiler(
                    GetAsyncJitWorkerCount(),
                    AsyncCompileQueueCapacity);
            }

            if (_jitBus != null && (!_cacheFlushOnlyInvalidation || _uncachedFastRamTraces))
            {
                _jitBus.JitCodeRangeWritten += InvalidateWrittenCodeRange;
                _subscribedToWriteInvalidation = true;
            }
        }

        private static IM68kCore CreateFallback(
            IM68kBus bus,
            M68kCpuState state,
            M68kInstructionFrequencyMatrix instructionFrequency,
            M68kJitCpuModel cpuModel)
            => cpuModel == M68kJitCpuModel.M68040
                ? new M68040Interpreter(bus, M68020CpuProfile.Ocs68040JitMaxSpeed, state, instructionFrequency)
                : new M68kInterpreter(bus, state, instructionFrequency, enableInstructionFetchWindow: true);

        public M68kCpuState State { get; }

        internal bool FallbackAttributionEnabled { get; set; }
        internal bool TraceAttributionEnabled { get; }

        internal bool AsyncCompilationIdle => _asyncCompiler?.IsIdle ?? true;

        public M68kJitCounters Counters
        {
            get
            {
                var counters = _counters;
                counters.V2UnsupportedOperationTop = FormatV2DiagnosticTop(_v2UnsupportedOperationCauses);
                counters.V2UnsupportedEaTop = FormatV2DiagnosticTop(_v2UnsupportedEaCauses);
                counters.V2GraphHoleTop = FormatV2DiagnosticTop(_v2GraphHoleCauses);
                counters.V2TraceHandoffBlockTop = FormatV2DiagnosticTop(_v2TraceHandoffBlockCauses);
                counters.V2TraceHandoffFailureTop = FormatV2DiagnosticTop(_v2TraceHandoffFailureCauses);
                counters.V2BranchPressureLimitTop = FormatV2DiagnosticTop(_v2BranchPressureLimitCauses);
                counters.V2BranchPressureTargetStateTop = FormatV2DiagnosticTop(_v2BranchPressureTargetStates);
                counters.PureTraceBatchLengthHistogram = FormatBatchLengthHistogram(_pureTraceBatchLengthBuckets);
                counters.PureTraceBatchWakeSourceTop = FormatV2DiagnosticTop(_pureTraceBatchWakeSources);
                counters.V2BusAccessBatchLengthHistogram = FormatBatchLengthHistogram(_v2BusAccessBatchLengthBuckets);
                counters.V2BusAccessBatchWakeSourceTop = FormatV2DiagnosticTop(_v2BusAccessBatchWakeSources);
                if (FallbackAttributionEnabled)
                {
                    counters.FallbackReasonTop = FormatFallbackReasonTop(_fallbackReasonCauses);
                    counters.FallbackInstructionTop = FormatFallbackInstructionTop(_fallbackInstructionCauses);
                    counters.FallbackRootTop = FormatFallbackRootTop(_fallbackRootCauses);
                }
                else
                {
                    counters.FallbackReasonTop = string.Empty;
                    counters.FallbackInstructionTop = string.Empty;
                    counters.FallbackRootTop = string.Empty;
                }
                if (_asyncCompiler != null)
                {
                    counters.AsyncMaxQueueDepth = Math.Max(counters.AsyncMaxQueueDepth, _asyncCompiler.MaxQueueDepth);
                }

                return counters;
            }
        }

        public bool InstructionFrequencyEnabled
        {
            get => _instructionFrequency.Enabled;
            set => _instructionFrequency.Enabled = value;
        }

        public M68kInstructionFrequencySnapshot CaptureInstructionFrequency()
            => _instructionFrequency.CaptureSnapshot();

        public void ResetInstructionFrequency()
            => _instructionFrequency.Reset();

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _asyncCompiler?.Dispose();
            if (_jitBus != null && _subscribedToWriteInvalidation)
            {
                _jitBus.JitCodeRangeWritten -= InvalidateWrittenCodeRange;
                _subscribedToWriteInvalidation = false;
            }
        }

        private static bool IsV2EnabledByDefault()
            => IsFeatureEnabledByDefault("COPPER_M68K_JIT_V2", defaultValue: true);

        private static bool IsV2Tier3EnabledByDefault()
        {
            var value = Environment.GetEnvironmentVariable("COPPER_M68K_JIT_V2_TIER3");
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsV2MemoryReadEnabledByDefault()
        {
            var value = Environment.GetEnvironmentVariable("COPPER_M68K_JIT_V2_MEMORY_READ");
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsV2BusAccessEnabledByDefault()
            => IsFeatureEnabledByDefault("COPPER_M68K_JIT_V2_BUS_ACCESS", defaultValue: true);

        private static bool IsV2FastReadEnabledByDefault()
        {
            var value = Environment.GetEnvironmentVariable("COPPER_M68K_JIT_V2_FAST_READ");
            if (string.Equals(value, "0", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "off", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "on", StringComparison.OrdinalIgnoreCase) ||
                IsV2EnabledByDefault();
        }

        private static bool IsV2BusGraphEnabledByDefault()
            => IsFeatureEnabledByDefault("COPPER_M68K_JIT_V2_BUS_GRAPH", defaultValue: true);

        private static bool IsFeatureEnabledByDefault(string variable, bool defaultValue)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (string.Equals(value, "0", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "off", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "on", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return defaultValue;
        }

        private static bool IsAsyncJitEnabledByDefault()
        {
            var value = Environment.GetEnvironmentVariable("COPPER_M68K_JIT_ASYNC");
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAsyncJitSyncFallbackEnabledByDefault()
        {
            var value = Environment.GetEnvironmentVariable("COPPER_M68K_JIT_ASYNC_SYNC_FALLBACK");
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsFallbackAttributionEnabledByDefault()
        {
            var value = Environment.GetEnvironmentVariable("COPPER_M68K_JIT_FALLBACK_ATTRIBUTION");
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
        }

        private static int GetAsyncJitWorkerCount()
        {
            var value = Environment.GetEnvironmentVariable("COPPER_M68K_JIT_ASYNC_WORKERS");
            if (int.TryParse(value, out var requested))
            {
                return Math.Clamp(requested, 1, Math.Max(1, Environment.ProcessorCount));
            }

            return Math.Min(2, Math.Max(1, Environment.ProcessorCount - 2));
        }

        private static bool IsV2InlineZeroWaitMemoryEnabled()
        {
            var value = Environment.GetEnvironmentVariable("COPPER_M68K_JIT_V2_INLINE_ZERO_WAIT");
            if (string.Equals(value, "0", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "off", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return string.IsNullOrWhiteSpace(value) ||
                string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
        }

        public int ExecuteInstruction()
        {
            var startCycles = State.Cycles;
            return ExecuteInstructions(1, null, NoOpBoundary.Instance) == 0
                ? 0
                : (int)(State.Cycles - startCycles);
        }

        // The host can widen an accelerated guarded batch only when it can
        // request a return to the motherboard boundary after a timed access.
        internal Action? GetTimedBusBoundaryRequest()
            => _uncachedFastRamTraces && _cpuModel == M68kJitCpuModel.M68040
                ? RequireTimedBusBoundary
                : null;

        private void RequireTimedBusBoundary()
        {
            _guardedBatchMustExit = true;
        }

        /// <inheritdoc />
        public M68kJitStatistics GetJitStatistics() => new(
            _counters.CompiledTraces, _counters.DirectIlInstructions + _counters.HelperIlInstructions,
            _counters.FallbackInstructions, _counters.Invalidations);

        private bool UsesM68040TranslationDispatch =>
            _cpuModel == M68kJitCpuModel.M68040 && !State.M68040Mmu.DirectIdentityAccessEnabled;

        public int ExecuteInstructions(int maxInstructions, long? targetCycle, IM68kInstructionBoundary boundary)
        {
            ArgumentNullException.ThrowIfNull(boundary);
            DrainAsyncCompileResults();
            var instructions = 0;
            while (!State.Halted &&
                instructions < maxInstructions &&
                (!targetCycle.HasValue || State.Cycles < targetCycle.Value))
            {
                DrainAsyncCompileResults();
                if (State.Stopped)
                {
                    if (!ExecuteStoppedInstruction(boundary, targetCycle, out var stoppedFastForwardedCycles))
                    {
                        break;
                    }

                    if (stoppedFastForwardedCycles > 0)
                    {
                        _counters.StoppedFastForwards++;
                        _counters.StoppedFastForwardCycles += Math.Max(0, stoppedFastForwardedCycles - 1);
                    }

                    instructions++;
                    continue;
                }

                var translationDispatch = UsesM68040TranslationDispatch;
                int traced;
                try
                {
                    // Only the Fast RAM loop tier can prove that every access
                    // in the slice is already covered by an identity ATC entry.
                    traced = translationDispatch
                        ? TryExecuteMappedFastRamLoop(maxInstructions - instructions, targetCycle, boundary)
                        : TryExecuteTrace(maxInstructions - instructions, targetCycle, boundary);
                }
                catch (M68040MmuFaultException ex) when (_cpuModel == M68kJitCpuModel.M68040)
                {
                    if (!HandleM68040CompiledMmuFault(ex.Fault, boundary))
                    {
                        break;
                    }

                    instructions++;
                    continue;
                }

                if (traced > 0)
                {
                    instructions += traced;
                    continue;
                }

                if (!ExecuteFallbackInstruction(boundary, translationDispatch))
                {
                    break;
                }

                instructions++;
            }

            DrainAsyncCompileResults();
            return instructions;
        }

        public void Reset(uint programCounter, uint stackPointer)
        {
            _fallback.Reset(programCounter, stackPointer);
            CaptureFallbackM68000PipelineState();
            ResetExecutionStateBookkeeping();
            ClearRuntimeState();
        }

        // Benchmark warmup must not be allowed to change the architectural starting state,
        // but compiled traces remain valid when the code image and generations are restored.
        internal void ResetForBenchmark(uint programCounter, uint stackPointer)
        {
            _fallback.Reset(programCounter, stackPointer);
            CaptureFallbackM68000PipelineState();
            ResetExecutionStateBookkeeping();
            _counters = default;
        }

        public void BeginSubroutine(uint address, uint stackPointer, uint returnAddress)
        {
            _fallback.BeginSubroutine(address, stackPointer, returnAddress);
            CaptureFallbackM68000PipelineState();
            ResetExecutionStateBookkeeping();
            ClearRuntimeState();
        }

        public void SwitchTaskContext(M68kCpuState next)
        {
            ArgumentNullException.ThrowIfNull(next);
            _fallback.SwitchTaskContext(next);
            CaptureFallbackM68000PipelineState();
            ResetExecutionStateBookkeeping();
            ClearRuntimeState();
        }

        public void RequestInterrupt(int level, uint vectorAddress)
        {
            // A compiled slice owns the current 68000 prefetch/bus state. An
            // exception is executed by the accurate fallback, so import that
            // state before it performs stack, vector, and handler prefetches.
            if (_fallbackPipelineStateTransfer != null && _m68000PipelineStateValid)
            {
                _fallbackPipelineStateTransfer.ImportM68000PipelineState(in _m68000PipelineState);
            }

            _fallback.RequestInterrupt(level, vectorAddress);
            CaptureFallbackM68000PipelineState();
        }

        long IM68000InterruptRecognition.LastInterruptSampleCycle
            => _fallback is IM68000InterruptRecognition recognition
                ? recognition.LastInterruptSampleCycle
                : long.MaxValue;

        bool IM68000InterruptRecognition.HasRecognizedInterrupt(
            int pinLevel,
            long pinChangeCycle,
            int interruptMask)
        {
            if (_fallback is not IM68000InterruptRecognition recognition)
            {
                return true;
            }

            if (_fallbackPipelineStateTransfer != null && _m68000PipelineStateValid)
            {
                _fallbackPipelineStateTransfer.ImportM68000PipelineState(
                    in _m68000PipelineState);
            }

            var recognized = recognition.HasRecognizedInterrupt(
                pinLevel,
                pinChangeCycle,
                interruptMask);
            CaptureFallbackM68000PipelineState();
            return recognized;
        }

        private int TryExecuteTrace(
            int maxInstructions,
            long? targetCycle,
            IM68kInstructionBoundary boundary,
            bool allowV2TraceHandoff = true)
        {
            _pendingFallbackReason = M68kJitFallbackReason.Unknown;
            // An RTE MOVEM continuation must consume its saved EA before any
            // warmed compiled route can perform ordinary address calculation.
            if (_fallback is M68kAdvancedTimingInterpreter { HasPendingM68040MovemContinuation: true }) return 0;
            // The interpreter handles both per-instruction and 040 flow tracing.
            if ((State.StatusRegister & _architecturalTraceMask) != 0)
                return 0;
            if (_requiresExactM68000PipelineFallback)
            {
                _pendingFallbackReason = M68kJitFallbackReason.ExactM68000Pipeline;
                return 0;
            }

            var pc = Normalize(State.ProgramCounter);
            // The trace index still uses the Amiga address canonicalization.
            // A full-width 68040 PC must never dispatch through a low-address alias.
            if (_cpuModel == M68kJitCpuModel.M68040 && State.ProgramCounter != pc)
                return 0;

            if (!CanUseJitForCacheState(pc, out var addressEligibilityChecked))
            {
                _pendingFallbackReason = M68kJitFallbackReason.CacheState;
                return 0;
            }

            if (!addressEligibilityChecked && _amigaBus != null && !IsJitEligibleInstructionAddress(pc))
            {
                RemoveTrace(pc);
                _pendingFallbackReason = M68kJitFallbackReason.IneligibleAddress;
                return 0;
            }

            if (_fastRamResume?.Loop != null)
            {
                var resumed = TryResumeFastRamLoop(maxInstructions, targetCycle, boundary);
                if (resumed != 0)
                    return resumed;
                if (Normalize(State.ProgramCounter) != pc)
                    return 0;
            }

            var trace = _fastRamFusionContinuation;
            if (trace != null)
            {
                _fastRamFusionContinuation = null;
                if (pc != _fastRamFusionContinuationPc || InstructionCacheEnabled)
                    trace = null;
            }

            if (trace == null && !_traces.TryGetValue(pc, out trace))
            {
                if (_canPromoteFastRamLoops && targetCycle.HasValue &&
                    boundary is IM68kBusAccessTraceBatchBoundary loopBoundary)
                {
                    var loopInstructions = TryExecuteFirstEntryFastRamLoop(pc, maxInstructions,
                        targetCycle.Value, loopBoundary);
                    if (loopInstructions != 0)
                        return loopInstructions;
                }

                if (FallbackAttributionEnabled)
                    _pendingFallbackReason = GetNoTraceFallbackReason(pc);
                return 0;
            }

            if (!TryValidateTraceGeneration(trace.Root, ref trace))
            {
                _pendingFallbackReason = M68kJitFallbackReason.GenerationMismatch;
                return 0;
            }

            var useClassicM68000Pipeline =
                _cpuModel == M68kJitCpuModel.M68000 &&
                _m68000PipelineStateValid &&
                trace.M68000V2Pipeline == M68000V2PipelineMode.Classic;
            var v2BatchExecuted = useClassicM68000Pipeline
                ? null
                : TryExecuteV2TraceBatch(
                    trace,
                    maxInstructions,
                    targetCycle,
                    boundary,
                    allowV2TraceHandoff);
            if (v2BatchExecuted.HasValue)
            {
                if (v2BatchExecuted.Value > 0 && _cpuModel == M68kJitCpuModel.M68000 &&
                    trace.M68000V2Pipeline != M68000V2PipelineMode.Preserve)
                {
                    _m68000PipelineStateValid = false;
                }

                if (v2BatchExecuted.Value == 0)
                {
                    _pendingFallbackReason = M68kJitFallbackReason.V2ExecuteZero;
                }

                return v2BatchExecuted.Value;
            }

            // Only the V2 delegate retires an instruction before checking
            // whether an uncached opcode changed during that instruction.
            if (_uncachedFastRamTraces &&
                (_uncachedCodeChanged || !InstructionCacheEnabled && IsUncachedFastCode(pc)))
            {
                _pendingFallbackReason = M68kJitFallbackReason.V2OnlyNoBatch;
                return 0;
            }

            var pureBatchExecuted = TryExecutePureTraceBatch(trace, maxInstructions, targetCycle, boundary);
            if (pureBatchExecuted.HasValue)
            {
                if (pureBatchExecuted.Value == 0)
                {
                    _pendingFallbackReason = M68kJitFallbackReason.PureBatchExecuteZero;
                }

                return pureBatchExecuted.Value;
            }

            var compiled = trace.Compiled;
            if (compiled == null)
            {
                _pendingFallbackReason = trace.V2Compiled == null
                    ? M68kJitFallbackReason.NoCompiledDelegate
                    : M68kJitFallbackReason.V2OnlyNoBatch;
                return 0;
            }

            _counters.TraceHits++;
            _fallbackFetchSynchronized = false;
            int executed;
            try
            {
                executed = compiled(this, maxInstructions, targetCycle ?? long.MaxValue, boundary);
            }
            catch (M68040MmuFaultException ex) when (ex.CompiledInstructionsBeforeFault >= 0)
            {
                var previousCycle = _compiledInstructionPreviousCycle;
                DeliverM68040CompiledMmuFault(ex.Fault, trace.Root);
                boundary.AfterInstruction(previousCycle, State.Cycles);
                RecordTraceInstructionKinds(trace, ex.CompiledInstructionsBeforeFault);
                return ex.CompiledInstructionsBeforeFault + 1;
            }
            if (executed == 0)
            {
                _counters.SideExits++;
                _pendingFallbackReason = M68kJitFallbackReason.ClassicSideExit;
            }
            else
            {
                RecordTraceInstructionKinds(trace, executed);
            }

            return executed;
        }

        private bool TryValidateTraceGeneration(uint pc, ref TraceEntry trace)
        {
            if (_cpuModel == M68kJitCpuModel.M68040 &&
                trace.M68040MmuGeneration != GetCurrentM68040MmuGeneration() &&
                (!trace.M68040TranslationChecksEnabled || !State.M68040Mmu.Enabled))
            {
                RemoveTrace(pc);
                _counters.M68040MmuGenerationGuardExits++;
                return false;
            }

            if (_cacheFlushOnlyInvalidation)
            {
                return true;
            }

            if (_amigaBus == null ||
                _amigaBus.CodeRangeGenerationMatches(
                    trace.CodeStart,
                    trace.ByteLength,
                    trace.StartGeneration,
                    trace.EndGeneration))
            {
                return true;
            }

            if (TraceCodeWordsMatch(trace))
            {
                trace = RefreshTraceGenerations(trace);
                _traces[pc] = trace;
                return true;
            }

            RemoveTrace(pc);
            _counters.GenerationMismatches++;
            _counters.GenerationGuardExits++;
            return false;
        }

        private M68kJitFallbackReason GetNoTraceFallbackReason(uint pc)
        {
            if (_blacklist.ContainsKey(pc))
            {
                return M68kJitFallbackReason.Blacklisted;
            }

            if (_hotCounters.ContainsKey(pc))
            {
                return M68kJitFallbackReason.Warming;
            }

            return M68kJitFallbackReason.NoTrace;
        }

        private int? TryExecuteV2TraceBatch(
            TraceEntry trace,
            int maxInstructions,
            long? targetCycle,
            IM68kInstructionBoundary boundary,
            bool allowV2TraceHandoff)
        {
            if (!targetCycle.HasValue ||
                !CanUseV2TraceForInstructionBudget(trace, maxInstructions) ||
                trace.V2Compiled == null ||
                !trace.V2PureCpuBatchEligible ||
                _v2DisabledRoots.Contains(trace.Root) ||
                _instructionFrequency.Enabled ||
                boundary is not IM68kPureCpuTraceBatchBoundary batchBoundary)
            {
                return TryExecuteV2BusAccessTraceBatch(trace, maxInstructions, targetCycle, boundary, out _, out _);
            }

            var previousCycle = State.Cycles;
            if (_uncachedFastRamTraces)
            {
                _uncachedCodeChanged = false;
                _guardedBatchMustExit = false;
            }
            if (!batchBoundary.TryBeginPureCpuTraceBatch(State, targetCycle.Value, out var batchTargetCycle) ||
                _guardedBatchMustExit)
            {
                return null;
            }

            if (State.Cycles < batchTargetCycle && TryGetCompiledFetchFault(trace.Root, out var fetchFault))
            {
                DeliverM68040CompiledMmuFault(fetchFault, trace.Root);
                batchBoundary.AfterPureCpuTraceBatch(previousCycle, State.Cycles, 1);
                return 1;
            }

            _counters.TraceHits++;
            _counters.V2TraceHits++;
            var executed = ExecuteV2PureTraceBatchChain(
                trace,
                maxInstructions,
                batchTargetCycle,
                boundary,
                out var outOfBlockHandoffTrace,
                out var handoffFetchFault);
            if (executed == 0)
            {
                _counters.SideExits++;
                _counters.V2SideExits++;
                _counters.V2SideExitEntryMismatch++;
                _counters.PureTraceBatchSideExits++;
                RecordV2ZeroInstructionExit(trace.Root);
                return 0;
            }

            batchBoundary.AfterPureCpuTraceBatch(previousCycle, State.Cycles, executed);
            int compiledInstructions = executed - (handoffFetchFault ? 1 : 0);
            _counters.DirectIlInstructions += compiledInstructions;
            _counters.DirectCpuIlInstructions += compiledInstructions;
            _counters.PureTraceBatchExecutions++;
            _counters.PureTraceBatchInstructions += executed;
            _counters.PureTraceBatchBoundaryCallsSaved += Math.Max(0, executed - 1);
            RecordTraceBatchDiagnostics(_pureTraceBatchLengthBuckets, _pureTraceBatchWakeSources, executed, boundary);

            if (allowV2TraceHandoff && trace.M68000V2Pipeline != M68000V2PipelineMode.Preserve &&
                outOfBlockHandoffTrace.V2Compiled != null &&
                executed < maxInstructions &&
                State.Cycles < targetCycle.Value &&
                !State.Halted &&
                !State.Stopped)
            {
                _counters.V2TraceHandoffAttempts++;
                var handoffExecuted = TryExecuteV2BusAccessTraceBatch(
                    outOfBlockHandoffTrace,
                    maxInstructions - executed,
                    targetCycle,
                    boundary,
                    out var handoffBlockReason,
                    out var busFetchFault);
                if (handoffExecuted is int handoffCount && handoffCount > 0)
                {
                    int compiledHandoffInstructions = handoffCount - (busFetchFault ? 1 : 0);
                    if (compiledHandoffInstructions > 0)
                    {
                        _counters.V2TraceHandoffExecutions++;
                        _counters.V2TraceHandoffInstructions += compiledHandoffInstructions;
                    }

                    return executed + handoffCount;
                }

                RecordV2TraceHandoffBlock(
                    handoffExecuted.HasValue ? "execute-zero" : handoffBlockReason,
                    outOfBlockHandoffTrace.Root);
            }

            return executed;
        }

        private int ExecuteV2PureTraceBatchChain(
            TraceEntry trace,
            int maxInstructions,
            long batchTargetCycle,
            IM68kInstructionBoundary boundary,
            out TraceEntry outOfBlockHandoffTrace,
            out bool handoffFetchFault)
        {
            outOfBlockHandoffTrace = TraceEntry.Empty;
            handoffFetchFault = false;
            var totalExecuted = 0;
            var remaining = maxInstructions;
            var current = trace;
            var pendingHandoff = false;
            while (remaining > 0 &&
                State.Cycles < batchTargetCycle &&
                !State.Halted &&
                !State.Stopped &&
                current.V2Compiled != null)
            {
                if (pendingHandoff && TryGetCompiledFetchFault(current.Root, out var fetchFault))
                {
                    ClearPendingV2OutOfBlockBranch();
                    DeliverM68040CompiledMmuFault(fetchFault, current.Root);
                    handoffFetchFault = true;
                    return totalExecuted + 1;
                }

                if (totalExecuted != 0)
                {
                    _counters.TraceHits++;
                    _counters.V2TraceHits++;
                }

                ClearPendingV2OutOfBlockBranch();
                _fallbackFetchSynchronized = false;
                var executed = current.V2Compiled(this, remaining, batchTargetCycle, boundary);
                if (executed == 0)
                {
                    return totalExecuted;
                }

                totalExecuted += executed;
                remaining -= executed;
                if (pendingHandoff)
                {
                    _counters.V2TraceHandoffExecutions++;
                    _counters.V2TraceHandoffInstructions += executed;
                    pendingHandoff = false;
                }

                if (_guardedBatchMustExit)
                {
                    ClearPendingV2OutOfBlockBranch();
                    break;
                }
                CompleteV2TraceExecution(current, executed);
                if (current.M68000V2Pipeline == M68000V2PipelineMode.Preserve)
                {
                    // The next trace must make its own decision about this live queue.
                    ClearPendingV2OutOfBlockBranch();
                    break;
                }
                if (!_v2PendingOutOfBlockBranch)
                {
                    if (State.Cycles >= batchTargetCycle && remaining > 0)
                    {
                        _counters.V2TraceHandoffNoCycleSlack++;
                        RecordV2TraceHandoffBlock("target-cycle", Normalize(State.ProgramCounter), countFailure: false);
                    }

                    break;
                }

                var pc = Normalize(_v2PendingOutOfBlockBranchTarget);
                if (_cpuModel == M68kJitCpuModel.M68040 && State.ProgramCounter != pc)
                {
                    ClearPendingV2OutOfBlockBranch();
                    break;
                }
                if (remaining <= 0 ||
                    State.Halted ||
                    State.Stopped)
                {
                    RecordV2OutOfBlockSideExit(
                        _v2PendingOutOfBlockBranchRoot,
                        _v2PendingOutOfBlockBranchTarget,
                        _v2PendingOutOfBlockBranchCodeStart,
                        _v2PendingOutOfBlockBranchByteLength,
                        _v2PendingOutOfBlockBranchIsFallthrough);
                    ClearPendingV2OutOfBlockBranch();
                    break;
                }

                if (State.Cycles >= batchTargetCycle)
                {
                    _counters.V2TraceHandoffNoCycleSlack++;
                    RecordV2TraceHandoffBlock("target-cycle", pc, countFailure: false);
                    ClearPendingV2OutOfBlockBranch();
                    break;
                }

                _counters.V2TraceHandoffAttempts++;
                if (TryGetCachedV2HandoffBlock(current.Root, pc, out var cachedBlockReason))
                {
                    RecordV2TraceHandoffBlock(cachedBlockReason, pc);
                    RecordV2OutOfBlockSideExit(
                        _v2PendingOutOfBlockBranchRoot,
                        _v2PendingOutOfBlockBranchTarget,
                        _v2PendingOutOfBlockBranchCodeStart,
                        _v2PendingOutOfBlockBranchByteLength,
                        _v2PendingOutOfBlockBranchIsFallthrough);
                    ClearPendingV2OutOfBlockBranch();
                    break;
                }

                if (!TryGetV2PureHandoffTrace(current.Root, pc, out var next, out var pureBlockReason))
                {
                    _ = TryGetV2BusHandoffTrace(
                        current.Root,
                        pc,
                        remaining,
                        batchTargetCycle,
                        boundary,
                        out outOfBlockHandoffTrace,
                        out var busBlockReason);
                    if (outOfBlockHandoffTrace.V2Compiled == null)
                    {
                        var blockReason = busBlockReason.Length == 0 ? pureBlockReason : busBlockReason;
                        CacheV2HandoffBlock(current.Root, pc, blockReason);
                        RecordV2TraceHandoffBlock(blockReason, pc);
                        RecordV2OutOfBlockSideExit(
                            _v2PendingOutOfBlockBranchRoot,
                            _v2PendingOutOfBlockBranchTarget,
                            _v2PendingOutOfBlockBranchCodeStart,
                            _v2PendingOutOfBlockBranchByteLength,
                            _v2PendingOutOfBlockBranchIsFallthrough);
                    }

                    ClearPendingV2OutOfBlockBranch();
                    break;
                }

                if (next.M68000V2Pipeline == M68000V2PipelineMode.Preserve)
                {
                    ClearPendingV2OutOfBlockBranch();
                    break;
                }

                if (_uncachedFastRamTraces && pc < current.CodeStart)
                    ObserveFastRamFusionEdge(current, pc);
                current = next;
                pendingHandoff = true;
            }

            return totalExecuted;
        }

        private bool TryGetV2PureHandoffTrace(uint sourceRoot, uint pc, out TraceEntry trace, out string blockReason)
        {
            trace = TraceEntry.Empty;
            blockReason = string.Empty;
            if (Normalize(State.ProgramCounter) != pc)
            {
                blockReason = "pc-mismatch";
                return false;
            }

            if (TryGetCachedV2HandoffTrace(sourceRoot, pc, out trace))
            {
                if (!trace.V2PureCpuBatchEligible)
                {
                    blockReason = "not-pure";
                    return false;
                }

                return true;
            }

            if (!TryGetTraceEntry(pc, out trace))
            {
                if (IsPendingV2GraphHoleTarget(pc))
                {
                    if (_asyncJitEnabled &&
                        TryMakeV2HandoffTargetTrace(pc, out trace, out blockReason))
                    {
                        CacheV2HandoffTrace(sourceRoot, pc, trace);
                        if (trace.V2PureCpuBatchEligible)
                        {
                            return true;
                        }

                        blockReason = "not-pure";
                        return false;
                    }

                    if (!string.IsNullOrEmpty(blockReason))
                    {
                        return false;
                    }

                    blockReason = "no-trace-graph-hole";
                    return false;
                }

                if (TryMakeV2HandoffTargetTrace(pc, out trace, out blockReason) &&
                    trace.V2PureCpuBatchEligible)
                {
                    CacheV2HandoffTrace(sourceRoot, pc, trace);
                    return true;
                }

                if (string.IsNullOrEmpty(blockReason))
                {
                    blockReason = "no-trace-unqueued";
                }

                return false;
            }

            if (trace.V2Compiled == null)
            {
                blockReason = "no-v2";
                return false;
            }

            if (!trace.V2PureCpuBatchEligible)
            {
                blockReason = "not-pure";
                return false;
            }

            if (_v2DisabledRoots.Contains(trace.Root))
            {
                blockReason = GetV2DisabledRootBlockReason(trace.Root);
                return false;
            }

            if (!TryValidateTraceGeneration(pc, ref trace))
            {
                blockReason = "generation";
                return false;
            }

            CacheV2HandoffTrace(sourceRoot, pc, trace);
            return true;
        }

        private bool TryGetV2BusHandoffTrace(
            uint sourceRoot,
            uint pc,
            int remaining,
            long batchTargetCycle,
            IM68kInstructionBoundary boundary,
            out TraceEntry trace,
            out string blockReason)
        {
            trace = TraceEntry.Empty;
            blockReason = string.Empty;
            if (!_v2BusAccessEnabled)
            {
                blockReason = "bus-disabled";
                return false;
            }

            if (remaining <= 0)
            {
                blockReason = "max-instructions";
                return false;
            }

            if (State.Cycles >= batchTargetCycle)
            {
                blockReason = "target-cycle";
                return false;
            }

            if (State.Halted)
            {
                blockReason = "halted";
                return false;
            }

            if (State.Stopped)
            {
                blockReason = "stopped";
                return false;
            }

            if (boundary is not IM68kBusAccessTraceBatchBoundary)
            {
                blockReason = "boundary";
                return false;
            }

            if (Normalize(State.ProgramCounter) != pc)
            {
                blockReason = "pc-mismatch";
                return false;
            }

            if (TryGetCachedV2HandoffTrace(sourceRoot, pc, out trace))
            {
                if (trace.V2PureCpuBatchEligible)
                {
                    blockReason = "pure";
                    return false;
                }

                return true;
            }

            if (!TryGetTraceEntry(pc, out trace))
            {
                if (IsPendingV2GraphHoleTarget(pc))
                {
                    if (_asyncJitEnabled &&
                        TryMakeV2HandoffTargetTrace(pc, out trace, out blockReason))
                    {
                        CacheV2HandoffTrace(sourceRoot, pc, trace);
                        if (!trace.V2PureCpuBatchEligible)
                        {
                            return true;
                        }

                        blockReason = "pure";
                        return false;
                    }

                    if (!string.IsNullOrEmpty(blockReason))
                    {
                        return false;
                    }

                    blockReason = "no-trace-graph-hole";
                    return false;
                }

                if (TryMakeV2HandoffTargetTrace(pc, out trace, out blockReason) &&
                    !trace.V2PureCpuBatchEligible)
                {
                    CacheV2HandoffTrace(sourceRoot, pc, trace);
                    return true;
                }

                if (string.IsNullOrEmpty(blockReason))
                {
                    blockReason = "no-trace-unqueued";
                }

                return false;
            }

            if (trace.V2Compiled == null)
            {
                blockReason = "no-v2";
                return false;
            }

            if (trace.V2PureCpuBatchEligible)
            {
                blockReason = "pure";
                return false;
            }

            if (_v2DisabledRoots.Contains(trace.Root))
            {
                blockReason = GetV2DisabledRootBlockReason(trace.Root);
                return false;
            }

            if (!TryValidateTraceGeneration(pc, ref trace))
            {
                blockReason = "generation";
                return false;
            }

            CacheV2HandoffTrace(sourceRoot, pc, trace);
            return true;
        }

        private bool TryGetTraceEntry(uint address, out TraceEntry trace)
        {
            if (_traces.TryGetValue(address, out var installed))
            {
                trace = installed;
                return true;
            }

            trace = TraceEntry.Empty;
            return false;
        }

        private bool TryGetCachedV2HandoffTrace(uint sourceRoot, uint target, out TraceEntry trace)
        {
            trace = TraceEntry.Empty;
            var key = GetV2HandoffCacheKey(sourceRoot, target);
            if (!_v2HandoffTraceCache.Contains(key))
            {
                return false;
            }

            if (!TryGetTraceEntry(target, out trace) ||
                trace.V2Compiled == null ||
                _v2DisabledRoots.Contains(trace.Root) ||
                !TryValidateTraceGeneration(target, ref trace))
            {
                _v2HandoffTraceCache.Remove(key);
                return false;
            }

            return true;
        }

        private bool TryGetCachedV2HandoffBlock(uint sourceRoot, uint target, out string reason)
        {
            reason = string.Empty;
            var key = GetV2HandoffCacheKey(sourceRoot, target);
            if (!_v2HandoffBlockCache.TryGetValue(key, out var cached))
            {
                return false;
            }

            target = Normalize(target);
            if (_amigaBus != null &&
                cached.TargetGeneration != _amigaBus.GetCodePageGeneration(target))
            {
                _v2HandoffBlockCache.Remove(key);
                return false;
            }

            _counters.V2TraceHandoffCacheHits++;
            reason = cached.Reason;
            return true;
        }

        private void CacheV2HandoffBlock(uint sourceRoot, uint target, string reason)
        {
            if (!CanCacheV2HandoffBlockReason(reason))
            {
                return;
            }

            target = Normalize(target);
            var key = GetV2HandoffCacheKey(sourceRoot, target);
            if (_v2HandoffBlockCache.ContainsKey(key))
            {
                return;
            }

            _v2HandoffBlockCache[key] = new V2HandoffBlockCacheEntry(
                reason,
                _amigaBus?.GetCodePageGeneration(target) ?? 0u);
            _counters.V2TraceHandoffCacheStores++;
        }

        private static bool CanCacheV2HandoffBlockReason(string reason)
        {
            if (string.IsNullOrEmpty(reason))
            {
                return false;
            }

            return reason is not (
                "boundary" or
                "entry-zero" or
                "execute-zero" or
                "generation" or
                "halted" or
                "max-instructions" or
                "pc-mismatch" or
                "stopped" or
                "target-cycle") &&
                !reason.StartsWith("no-trace-queued", StringComparison.Ordinal) &&
                !reason.StartsWith("no-trace-compiling", StringComparison.Ordinal) &&
                !reason.StartsWith("no-trace-installed", StringComparison.Ordinal) &&
                !reason.StartsWith("no-trace-stale", StringComparison.Ordinal) &&
                !reason.StartsWith("no-trace-superseded", StringComparison.Ordinal) &&
                !reason.StartsWith("no-trace-snapshot-failed", StringComparison.Ordinal);
        }

        private void CacheV2HandoffTrace(uint sourceRoot, uint target, TraceEntry trace)
        {
            if (trace.V2Compiled != null)
            {
                var key = GetV2HandoffCacheKey(sourceRoot, target);
                _v2HandoffQueuePressures.Remove(Normalize(target));
                _v2HandoffTraceCache.Add(key);
                _v2HandoffBlockCache.Remove(key);
            }
        }

        private static ulong GetV2HandoffCacheKey(uint sourceRoot, uint target)
        {
            sourceRoot = Normalize(sourceRoot);
            target = Normalize(target);
            return sourceRoot >= 0x1000_0000u || target >= 0x1000_0000u
                ? ((ulong)(sourceRoot | 0x8000_0000u) << 32) | target
                : ((ulong)sourceRoot << 24) | target;
        }

        private static void DecodeV2HandoffCacheKey(ulong key, out uint source, out uint target)
        {
            if ((key & 0x8000_0000_0000_0000UL) != 0)
            {
                source = (uint)(key >> 32) & 0x7FFF_FFFFu;
                target = (uint)key;
                return;
            }

            source = (uint)(key >> 24);
            target = (uint)(key & 0x00FF_FFFFu);
        }

        private bool IsPendingV2GraphHoleTarget(uint target)
        {
            if (!_v2PendingOutOfBlockBranch ||
                _v2PendingOutOfBlockBranchByteLength <= 0)
            {
                return false;
            }

            var codeStart = Normalize(_v2PendingOutOfBlockBranchCodeStart);
            var offset = Normalize(target - codeStart);
            return offset < (uint)_v2PendingOutOfBlockBranchByteLength;
        }

        private bool TryMakeV2HandoffTargetTrace(uint target, out TraceEntry trace, out string blockReason)
        {
            trace = TraceEntry.Empty;
            blockReason = string.Empty;
            target = Normalize(target);
            if (!_v2Enabled)
            {
                blockReason = "no-trace-v2-disabled";
                return false;
            }

            if (_amigaBus == null)
            {
                blockReason = "no-trace-no-bus";
                return false;
            }

            if (_amigaBus.IsChipRamAddress(target))
            {
                blockReason = "no-trace-chip";
                return false;
            }

            if (_v2DisabledRoots.Contains(target))
            {
                blockReason = "no-trace-" + GetV2DisabledRootBlockReason(target);
                return false;
            }

            DrainAsyncCompileResults();
            if (TryGetInstalledV2HandoffTargetTrace(target, out trace))
            {
                _v2HandoffQueuePressures.Remove(target);
                blockReason = "no-trace-installed-drained";
                return true;
            }

            if (!M68kDecoder.TryDecode(_amigaBus, target, out var instruction, out _, _cpuModel))
            {
                blockReason = "no-trace-decode";
                return false;
            }

            if (!IsV2Instruction(instruction, out _))
            {
                blockReason = "no-trace-unsupported";
                return false;
            }

            if (!_asyncJitEnabled)
            {
                blockReason = "no-trace-sync-disabled";
                return false;
            }

            var handoffPressure = IncrementV2HandoffQueuePressure(target);
            if (TryQueueAsyncTraceCompilation(
                target,
                V2TraceTier.Tier0,
                M68kJitCompileReason.Handoff,
                CompileThreshold * 8 + Math.Min(handoffPressure, 4096) * 64,
                branchPressurePromotion: false,
                out var queueResult))
            {
                blockReason = queueResult switch
                {
                    M68kAsyncJitQueueResult.Queued => "no-trace-queued",
                    M68kAsyncJitQueueResult.DedupedPending => "no-trace-queued-pending",
                    M68kAsyncJitQueueResult.DedupedCompiling => "no-trace-compiling",
                    _ => "no-trace-queue-dropped"
                };
                DrainAsyncCompileResults();
                if (TryGetInstalledV2HandoffTargetTrace(target, out trace))
                {
                    _v2HandoffQueuePressures.Remove(target);
                    blockReason = "no-trace-installed-drained";
                    return true;
                }

                _counters.V2TraceHandoffQueuedNotReady++;
                return false;
            }

            blockReason = "no-trace-snapshot-failed";
            if (!_asyncJitSyncFallbackEnabled)
            {
                return false;
            }

            if (!TryCompileTrace(target, M68kJitCompileReason.Handoff, out trace))
            {
                _blacklist[target] = BlacklistHits;
                _counters.BlacklistCount++;
                blockReason = "no-trace-compile-failed";
                return false;
            }

            AddTrace(trace);
            _v2HandoffQueuePressures.Remove(target);
            _counters.CompiledTraces++;
            if (trace.V2Compiled == null)
            {
                blockReason = "no-trace-compiled-no-v2";
                return false;
            }

            blockReason = "no-trace-compiled";
            return true;
        }

        private bool TryGetInstalledV2HandoffTargetTrace(uint target, out TraceEntry trace)
        {
            trace = TraceEntry.Empty;
            target = Normalize(target);
            if (!TryGetTraceEntry(target, out trace) ||
                trace.V2Compiled == null ||
                _v2DisabledRoots.Contains(trace.Root) ||
                !TryValidateTraceGeneration(target, ref trace))
            {
                return false;
            }

            return true;
        }

        private int IncrementV2HandoffQueuePressure(uint target)
        {
            target = Normalize(target);
            _v2HandoffQueuePressures.TryGetValue(target, out var pressure);
            pressure = Math.Min(16_384, pressure + 1);
            _v2HandoffQueuePressures[target] = pressure;
            return pressure;
        }

        private int? TryExecuteV2BusAccessTraceBatch(
            TraceEntry trace,
            int maxInstructions,
            long? targetCycle,
            IM68kInstructionBoundary boundary,
            out string unavailableReason,
            out bool fetchFault)
        {
            unavailableReason = string.Empty;
            fetchFault = false;
            if (trace.V2Compiled == null)
            {
                unavailableReason = "no-v2";
                return null;
            }

            if (trace.V2PureCpuBatchEligible)
            {
                unavailableReason = "pure";
                return null;
            }

            if (_v2DisabledRoots.Contains(trace.Root))
            {
                unavailableReason = GetV2DisabledRootBlockReason(trace.Root);
                return null;
            }

            if (!targetCycle.HasValue)
            {
                unavailableReason = "no-target-cycle";
                return null;
            }

            if (!CanUseV2TraceForInstructionBudget(trace, maxInstructions))
            {
                unavailableReason = "max-instructions";
                return null;
            }

            if (_instructionFrequency.Enabled)
            {
                unavailableReason = "frequency";
                return null;
            }

            if (boundary is not IM68kBusAccessTraceBatchBoundary batchBoundary)
            {
                unavailableReason = "boundary";
                return null;
            }

            var previousCycle = State.Cycles;
            if (_uncachedFastRamTraces)
            {
                _uncachedCodeChanged = false;
                _guardedBatchMustExit = false;
            }
            if (!batchBoundary.TryBeginBusAccessTraceBatch(State, targetCycle.Value, out var batchTargetCycle) ||
                _guardedBatchMustExit)
            {
                unavailableReason = "boundary-refused";
                return null;
            }

            if (State.Cycles < batchTargetCycle && TryGetCompiledFetchFault(trace.Root, out var entryFault))
            {
                fetchFault = true;
                DeliverM68040CompiledMmuFault(entryFault, trace.Root);
                batchBoundary.AfterBusAccessTraceBatch(previousCycle, State.Cycles, 1);
                return 1;
            }

            _counters.TraceHits++;
            _counters.V2TraceHits++;
            var executed = ExecuteV2BusAccessTraceBatchChain(
                trace,
                maxInstructions,
                batchTargetCycle,
                batchBoundary,
                out var directCpuInstructions,
                out var directMemoryInstructions,
                out fetchFault);
            if (executed == 0)
            {
                _counters.SideExits++;
                _counters.V2SideExits++;
                _counters.V2SideExitEntryMismatch++;
                RecordV2ZeroInstructionExit(trace.Root);
                return 0;
            }

            batchBoundary.AfterBusAccessTraceBatch(previousCycle, State.Cycles, executed);
            _counters.DirectIlInstructions += executed - (fetchFault ? 1 : 0);
            _counters.DirectCpuIlInstructions += directCpuInstructions;
            _counters.DirectMemoryIlInstructions += directMemoryInstructions;
            _counters.V2BusAccessBatchExecutions++;
            _counters.V2BusAccessBatchInstructions += executed;
            _counters.V2BusAccessBatchBoundaryCallsSaved += Math.Max(0, executed - 1);
            RecordTraceBatchDiagnostics(_v2BusAccessBatchLengthBuckets, _v2BusAccessBatchWakeSources, executed, boundary);
            return executed;
        }

        private static bool CanUseV2TraceForInstructionBudget(TraceEntry trace, int maxInstructions)
        {
            if (maxInstructions > 1)
            {
                return true;
            }

            return maxInstructions == 1 && (trace.HasFastRamFusionEntries || trace.Compiled == null ||
                trace.M68000V2Pipeline == M68000V2PipelineMode.Preserve);
        }

        private static bool IsRomTraceRoot(uint root)
            => root is >= 0x00F8_0000 and < 0x0100_0000;

        private int ExecuteV2BusAccessTraceBatchChain(
            TraceEntry trace,
            int maxInstructions,
            long batchTargetCycle,
            IM68kBusAccessTraceBatchBoundary boundary,
            out int directCpuInstructions,
            out int directMemoryInstructions,
            out bool handoffFetchFault)
        {
            handoffFetchFault = false;
            var totalExecuted = 0;
            var remaining = maxInstructions;
            var current = trace;
            var pendingHandoff = false;
            directCpuInstructions = 0;
            directMemoryInstructions = 0;
            while (remaining > 0 &&
                State.Cycles < batchTargetCycle &&
                !State.Halted &&
                !State.Stopped &&
                current.V2Compiled != null &&
                current.M68000V2Pipeline != M68000V2PipelineMode.Preserve)
            {
                if (pendingHandoff && TryGetCompiledFetchFault(current.Root, out var fetchFault))
                {
                    ClearPendingV2OutOfBlockBranch();
                    DeliverM68040CompiledMmuFault(fetchFault, current.Root);
                    handoffFetchFault = true;
                    return totalExecuted + 1;
                }

                if (totalExecuted != 0)
                {
                    _counters.TraceHits++;
                    _counters.V2TraceHits++;
                }

                ClearPendingV2OutOfBlockBranch();
                var currentIsPure = current.V2PureCpuBatchEligible;
                _fallbackFetchSynchronized = false;
                var loopInstructions = TryExecuteFastRamLoop(
                    current, remaining, batchTargetCycle, boundary, out var wholeLapInstructions);
                if (loopInstructions != 0)
                {
                    _counters.V2BoundLapInstructions += wholeLapInstructions;
                    _counters.V2BoundLapBatches++;
                    directMemoryInstructions += loopInstructions;
                    return totalExecuted + loopInstructions;
                }

                int executed;
                try
                {
                    if (_directRamBus == null)
                    {
                        executed = current.V2Compiled(this, remaining, batchTargetCycle, boundary);
                    }
                    else
                    {
                        try
                        {
                            executed = current.V2Compiled(this, remaining, batchTargetCycle, boundary);
                        }
                        finally
                        {
                            FlushM68040DirectRamWork();
                        }
                    }
                }
                catch (M68040MmuFaultException ex) when (ex.CompiledInstructionsBeforeFault >= 0)
                {
                    DeliverM68040CompiledMmuFault(ex.Fault, current.Root);
                    directMemoryInstructions += ex.CompiledInstructionsBeforeFault;
                    // The batch boundary includes the faulting instruction once.
                    return totalExecuted + ex.CompiledInstructionsBeforeFault + 1;
                }
                if (executed == 0)
                {
                    if (pendingHandoff)
                    {
                        RecordV2TraceHandoffBlock("entry-zero", current.Root);
                    }

                    return totalExecuted;
                }

                if (pendingHandoff)
                {
                    _counters.V2TraceHandoffExecutions++;
                    _counters.V2TraceHandoffInstructions += executed;
                    pendingHandoff = false;
                }

                totalExecuted += executed;
                remaining -= executed;
                if (currentIsPure)
                {
                    directCpuInstructions += executed;
                }
                else
                {
                    directMemoryInstructions += executed;
                }

                if (_guardedBatchMustExit)
                {
                    ClearPendingV2OutOfBlockBranch();
                    break;
                }
                CompleteV2TraceExecution(current, executed);
                if (!_v2PendingOutOfBlockBranch)
                {
                    if (State.Cycles >= batchTargetCycle && remaining > 0)
                    {
                        _counters.V2TraceHandoffNoCycleSlack++;
                        RecordV2TraceHandoffBlock("target-cycle", Normalize(State.ProgramCounter), countFailure: false);
                    }

                    break;
                }

                var pc = Normalize(_v2PendingOutOfBlockBranchTarget);
                if (_cpuModel == M68kJitCpuModel.M68040 && State.ProgramCounter != pc)
                {
                    ClearPendingV2OutOfBlockBranch();
                    break;
                }
                if (State.Cycles >= batchTargetCycle)
                {
                    _counters.V2TraceHandoffNoCycleSlack++;
                    RecordV2TraceHandoffBlock("target-cycle", pc, countFailure: false);
                    ClearPendingV2OutOfBlockBranch();
                    break;
                }

                if (remaining <= 0 ||
                    State.Halted ||
                    State.Stopped)
                {
                    ClearPendingV2OutOfBlockBranch();
                    break;
                }

                if (_canPromoteFastRamLoops)
                    ObserveFastRamLoopBackedge(current.Root, pc, boundary);

                _counters.V2TraceHandoffAttempts++;
                if (_uncachedFastRamTraces &&
                    Normalize(State.ProgramCounter) == pc &&
                    TryGetCachedV2HandoffTrace(current.Root, pc, out var linked))
                {
                    ClearPendingV2OutOfBlockBranch();
                    current = linked;
                    pendingHandoff = true;
                    continue;
                }

                if (TryGetCachedV2HandoffBlock(current.Root, pc, out var cachedBlockReason))
                {
                    RecordV2TraceHandoffBlock(cachedBlockReason, pc);
                    RecordV2OutOfBlockSideExit(
                        _v2PendingOutOfBlockBranchRoot,
                        _v2PendingOutOfBlockBranchTarget,
                        _v2PendingOutOfBlockBranchCodeStart,
                        _v2PendingOutOfBlockBranchByteLength,
                        _v2PendingOutOfBlockBranchIsFallthrough);
                    ClearPendingV2OutOfBlockBranch();
                    break;
                }

                if (!TryGetV2BusHandoffTrace(
                    current.Root,
                    pc,
                    remaining,
                    batchTargetCycle,
                    boundary,
                    out var next,
                    out var busBlockReason) &&
                    !TryGetV2PureHandoffTrace(current.Root, pc, out next, out var pureBlockReason))
                {
                    var blockReason = SelectV2BusThenPureHandoffBlockReason(busBlockReason, pureBlockReason);
                    CacheV2HandoffBlock(current.Root, pc, blockReason);
                    RecordV2TraceHandoffBlock(blockReason, pc);
                    RecordV2OutOfBlockSideExit(
                        _v2PendingOutOfBlockBranchRoot,
                        _v2PendingOutOfBlockBranchTarget,
                        _v2PendingOutOfBlockBranchCodeStart,
                        _v2PendingOutOfBlockBranchByteLength,
                        _v2PendingOutOfBlockBranchIsFallthrough);
                    ClearPendingV2OutOfBlockBranch();
                    break;
                }

                ClearPendingV2OutOfBlockBranch();
                current = next;
                pendingHandoff = true;
            }

            return totalExecuted;
        }

        private static string SelectV2BusThenPureHandoffBlockReason(string busBlockReason, string pureBlockReason)
        {
            if (string.IsNullOrEmpty(busBlockReason))
            {
                return pureBlockReason;
            }

            if (string.IsNullOrEmpty(pureBlockReason))
            {
                return busBlockReason;
            }

            if (busBlockReason == "pure")
            {
                return pureBlockReason;
            }

            return pureBlockReason == "not-pure"
                ? busBlockReason
                : pureBlockReason;
        }

        private int? TryExecutePureTraceBatch(
            TraceEntry trace,
            int maxInstructions,
            long? targetCycle,
            IM68kInstructionBoundary boundary)
        {
            if (!targetCycle.HasValue ||
                maxInstructions <= 1 ||
                !trace.PureCpuBatchEligible ||
                boundary is not IM68kPureCpuTraceBatchBoundary batchBoundary)
            {
                return null;
            }

            var pureCompiled = trace.PureCompiled;
            if (pureCompiled == null)
            {
                return null;
            }

            var previousCycle = State.Cycles;
            if (!batchBoundary.TryBeginPureCpuTraceBatch(State, targetCycle.Value, out var batchTargetCycle))
            {
                return null;
            }

            if (State.Cycles < batchTargetCycle && TryGetCompiledFetchFault(trace.Root, out var fetchFault))
            {
                DeliverM68040CompiledMmuFault(fetchFault, trace.Root);
                batchBoundary.AfterPureCpuTraceBatch(previousCycle, State.Cycles, 1);
                return 1;
            }

            _counters.TraceHits++;
            _fallbackFetchSynchronized = false;
            var executed = pureCompiled(this, maxInstructions, batchTargetCycle, boundary);
            if (executed == 0)
            {
                _counters.SideExits++;
                _counters.PureTraceBatchSideExits++;
                return 0;
            }

            batchBoundary.AfterPureCpuTraceBatch(previousCycle, State.Cycles, executed);
            RecordTraceInstructionKinds(trace, executed);
            _counters.PureTraceBatchExecutions++;
            _counters.PureTraceBatchInstructions += executed;
            _counters.PureTraceBatchBoundaryCallsSaved += Math.Max(0, executed - 1);
            RecordTraceBatchDiagnostics(_pureTraceBatchLengthBuckets, _pureTraceBatchWakeSources, executed, boundary);
            return executed;
        }

        private bool ExecuteFallbackInstruction(IM68kInstructionBoundary boundary, bool translationDispatch)
        {
            if (!boundary.BeforeInstruction())
            {
                return false;
            }

            var previousCycle = State.Cycles;
            var root = Normalize(State.ProgramCounter);
            // The 040 max-speed interpreter already publishes the fetched
            // opcode for uncached Fast RAM. Require a different prior PC so
            // a fetch fault cannot make stale instruction metadata look new.
            var reuseFastRamOpcode = _cpuModel == M68kJitCpuModel.M68040 &&
                (State.CacheControlRegister & M68040InstructionCacheEnable) == 0 &&
                State.M68040Mmu.DirectIdentityAccessEnabled &&
                State.LastInstructionProgramCounter != root &&
                M68020CpuProfile.ClassifyTarget(root) == M68020MemoryTarget.RealFastRam &&
                _bus is IM68kCodeReader;
            ushort opcode = 0;
            var opcodeAvailable = !reuseFastRamOpcode && TryReadInstructionWord(root, out opcode);
            if (_fallbackPipelineStateTransfer != null &&
                _m68000PipelineStateValid)
            {
                _fallbackPipelineStateTransfer.ImportM68000PipelineState(in _m68000PipelineState);
            }
            else if (_fallbackFetchSynchronization != null &&
                (!_fallbackFetchSynchronized || _fallbackExpectedProgramCounter != State.ProgramCounter))
            {
                _fallbackFetchSynchronization.SynchronizeInstructionFetch();
            }

            _fallback.ExecuteInstruction();
            if (reuseFastRamOpcode)
            {
                if (State.LastInstructionProgramCounter == root)
                {
                    opcode = State.LastOpcode;
                    opcodeAvailable = true;
                }
                else
                {
                    opcodeAvailable = TryReadInstructionWord(root, out opcode);
                }
            }
            CaptureFallbackM68000PipelineState();
            _fallbackFetchSynchronized = true;
            _fallbackExpectedProgramCounter = State.ProgramCounter;
            _classicCompiledBusSynchronized = false;
            boundary.AfterInstruction(previousCycle, State.Cycles);
            _counters.FallbackInstructions++;
            if (FallbackAttributionEnabled)
                RecordFallbackAttribution(root, opcodeAvailable, opcode,
                    translationDispatch ? M68kJitFallbackReason.M68040Translation : null);
            if (opcodeAvailable && _cpuModel == M68kJitCpuModel.M68040)
            {
                RecordM68040FpuFallback(opcode);
                if (_canPromoteFastRamLoops && (opcode is >= 0x6200 and < 0x7000 || (opcode & 0xFFF8) == 0x51C8) &&
                    State.LastInstructionProgramCounter == root && State.M68040Mmu.CanGuardIdentityAtc &&
                    boundary is IM68kBusAccessTraceBatchBoundary batch)
                    ObserveFastRamLoopBackedge(root, State.ProgramCounter, batch);
            }

            if (opcodeAvailable && ShouldFlushM68040JitAfterFallback(root, opcode))
            {
                _counters.Invalidations++;
                ClearRuntimeState();
            }

            ObserveHotRoot(root);
            return true;
        }

        private void CaptureFallbackM68000PipelineState()
        {
            if (_fallbackPipelineStateTransfer == null)
            {
                _m68000PipelineStateValid = false;
                return;
            }

            _m68000PipelineState = _fallbackPipelineStateTransfer.ExportM68000PipelineState();
            _m68000PipelineStateValid = true;
        }

        public M68000PrefetchDiagnosticState CapturePrefetchDiagnosticState()
            => new(
                State.ProgramCounter,
                State.Cycles,
                _m68000PipelineState.PrefetchAddress,
                _m68000PipelineState.PrefetchCount,
                _m68000PipelineState.Word0,
                _m68000PipelineState.Word1,
                _m68000PipelineState.ReadyCycle0,
                _m68000PipelineState.ReadyCycle1,
                _m68000PipelineState.NextBusTransferCycle,
                _m68000PipelineState.RetireBusCycle,
                _compiledInstructionPreviousCycle,
                State.Cycles,
                _m68000PipelineState.PendingInternalCycles,
                _m68000PipelineState.SkipRetirePrefetchTopUp,
                _m68000PipelineState.HasPendingPrefetch,
                _m68000PipelineState.PendingPrefetchAddress,
                _m68000PipelineState.PendingPrefetchEarliestCycle,
                IplPipelineState: _m68000PipelineState.IplPipelineState,
                LastInterruptSampleCycle: _m68000PipelineState.LastInterruptSampleCycle);

        private void RecordFallbackAttribution(
            uint pc,
            bool opcodeAvailable,
            ushort opcode,
            M68kJitFallbackReason? reasonOverride = null)
        {
            if (!FallbackAttributionEnabled)
            {
                return;
            }

            var reason = reasonOverride ?? _pendingFallbackReason;
            if (reason == M68kJitFallbackReason.Unknown)
            {
                reason = M68kJitFallbackReason.NoTrace;
            }

            _fallbackReasonCauses.TryGetValue(reason, out var reasonCount);
            _fallbackReasonCauses[reason] = reasonCount + 1;

            var causeKey = GetFallbackInstructionCauseKey(pc, opcodeAvailable, opcode, out var cause);
            var instructionKey = new M68kJitFallbackInstructionKey(reason, cause);
            _fallbackInstructionCauses.TryGetValue(instructionKey, out var instructionCount);
            _fallbackInstructionCauses[instructionKey] = instructionCount + 1;

            var rootKey = new M68kJitFallbackRootKey(reason, causeKey);
            _fallbackRootCauses.TryGetValue(rootKey, out var rootCount);
            _fallbackRootCauses[rootKey] = rootCount + 1;
        }

        private ulong GetFallbackInstructionCauseKey(uint pc, bool opcodeAvailable, ushort opcode, out string cause)
        {
            var normalizedPc = Normalize(pc);
            var opcodePart = opcodeAvailable ? opcode : 0x1_0000u;
            var key = ((ulong)normalizedPc << 17) | opcodePart;
            if (_fallbackInstructionCauseCache.TryGetValue(key, out cause!))
            {
                return key;
            }

            cause = FormatFallbackInstructionCause(normalizedPc, opcodeAvailable, opcode);
            _fallbackInstructionCauseCache[key] = cause;
            return key;
        }

        private string FormatFallbackInstructionCause(uint pc, bool opcodeAvailable, ushort opcode)
        {
            if (opcodeAvailable && _amigaBus != null &&
                M68kDecoder.TryDecode(CreateTraceCodeReader(), pc, out var instruction, out _, _cpuModel))
            {
                return FormatV2InstructionCause(instruction);
            }

            if (opcodeAvailable)
            {
                return "opcode:0x" + opcode.ToString("X4");
            }

            return "fetch";
        }

        private static bool IsM68040FpuOpcode(ushort opcode)
            => (opcode & 0xFF00) == 0xF200 || (opcode & 0xFFC0) is 0xF300 or 0xF340;

        private void RecordM68040FpuFallback(ushort opcode)
        {
            if (!IsM68040FpuOpcode(opcode))
            {
                return;
            }

            _counters.M68040FpuFallbackInstructions++;
            if ((opcode & 0xFFC0) is not (0xF280 or 0xF2C0 or 0xF240))
            {
                return;
            }

            var mode = (opcode >> 3) & 7;
            var register = opcode & 7;
            if ((opcode & 0xFFC0) == 0xF240 && mode == 7 && register is >= 2 and <= 4)
            {
                _counters.M68040FpuTrapSlowPathExits++;
            }
            else
            {
                _counters.M68040FpuBsunSlowPathExits++;
            }
        }

        private bool TryGetCompiledFetchFault(uint pc, out M68040MmuFault fault)
        {
            fault = default;
            // Query dynamic mapping only once this trace is allowed to run.
            // A rejection here is the fault of the opcode fetch that the JIT replaced.
            if (_hasStablePhysicalMapping || _cpuModel != M68kJitCpuModel.M68040 ||
                State.ProgramCounter != pc || State.Halted || State.Stopped ||
                TryTranslateM68040Address(pc, M68kBusAccessKind.CpuInstructionFetch,
                    write: false, byteCount: 2, out _, out fault))
            {
                return false;
            }

            fault = fault with { StackedProgramCounter = pc, ByteCount = 2 };
            return true;
        }

        private bool HandleM68040CompiledMmuFault(M68040MmuFault fault, IM68kInstructionBoundary boundary)
        {
            if (_cpuModel != M68kJitCpuModel.M68040)
            {
                return false;
            }

            var previousCycle = _compiledInstructionCycleFloorActive
                ? _compiledInstructionPreviousCycle
                : State.Cycles;
            DeliverM68040CompiledMmuFault(fault, Normalize(State.LastInstructionProgramCounter));
            boundary.AfterInstruction(previousCycle, State.Cycles);
            return true;
        }

        private void DeliverM68040CompiledMmuFault(M68040MmuFault fault, uint traceRoot)
        {
            var instructionPc = Normalize(State.LastInstructionProgramCounter);
            var instructionStart = _compiledInstructionCycleFloorActive ? _compiledInstructionPreviousCycle : State.Cycles;
            _compiledInstructionCycleFloorActive = false;
            var faultStatus = ResolveM68040CompiledFaultStatus(fault);
            var bypass = State.M68040Mmu.BypassTranslation;
            State.M68040Mmu.BypassTranslation = true;
            try
            {
                if (!((M68040Interpreter)_fallback).TryRaiseCompiledTransferAccessFault(fault, instructionPc))
                {
                    State.Cycles = instructionStart;
                    var stackedPc = fault.StackedProgramCounter ??
                        (fault.AccessKind == M68kBusAccessKind.CpuInstructionFetch ? fault.LogicalAddress : instructionPc);
                    State.M68040Mmu.Status = faultStatus;
                    RaiseM68040Format0Exception(2, stackedPc, 34);
                }
            }
            catch (M68040MmuFaultException)
            {
                ((M68040Interpreter)_fallback).LatchAccessErrorDoubleFault();
                AddCycles(34); // Retain the compiled access-fault timing policy.
            }
            finally
            {
                State.M68040Mmu.BypassTranslation = bypass;
            }

            _counters.SideExits++;
            RemoveTrace(traceRoot);
        }

        private uint ResolveM68040CompiledFaultStatus(M68040MmuFault fault)
        {
            if (fault.Status != 0)
            {
                return fault.Status;
            }

            var supervisor = (State.StatusRegister & M68kCpuState.Supervisor) != 0;
            try
            {
                if (!State.M68040Mmu.TryTranslate(
                    fault.LogicalAddress,
                    fault.AccessKind,
                    fault.Write,
                    supervisor,
                    _readPhysicalLongForM68040Mmu,
                    out _,
                    out var refreshedFault) &&
                    refreshedFault.Status != 0)
                {
                    return refreshedFault.Status;
                }
            }
            catch (M68kEmulationException)
            {
            }
            catch (IndexOutOfRangeException)
            {
            }

            return 0x0000_0010u |
                (fault.Write ? 0x0000_0100u : 0) |
                (supervisor ? 0x0000_0200u : 0);
        }

        private void RaiseM68040Format0Exception(int vector, uint stackedProgramCounter, int cycles)
        {
            var savedStatusRegister = State.StatusRegister;
            State.RecordException(vector, stackedProgramCounter, savedStatusRegister);
            State.StatusRegister = (ushort)((State.StatusRegister | M68kCpuState.Supervisor) & ~0xc000);
            PushWord((ushort)((vector * 4) & 0x0FFF));
            PushLong(stackedProgramCounter);
            PushWord(savedStatusRegister);
            State.ProgramCounter = ReadLong(State.VectorBaseRegister + ((uint)vector * 4));
            AddCycles(cycles);
        }

        private void RaiseM68040FpuFormat2Exception(
            int vector,
            uint stackedProgramCounter,
            uint effectiveAddress,
            int cycles)
            => RaiseM68040FpuFormatException(2, vector, stackedProgramCounter, effectiveAddress, cycles);

        private void RaiseM68040FpuFormat3Exception(
            int vector,
            uint stackedProgramCounter,
            uint effectiveAddress,
            int cycles)
            => RaiseM68040FpuFormatException(3, vector, stackedProgramCounter, effectiveAddress, cycles);

        private void RaiseM68040FpuFormatException(
            int format,
            int vector,
            uint stackedProgramCounter,
            uint effectiveAddress,
            int cycles)
        {
            var pending = State.M68040PendingFpuExceptions.Begin(format, vector, stackedProgramCounter);
            var savedStatusRegister = State.StatusRegister;
            State.RecordException(vector, stackedProgramCounter, savedStatusRegister);
            State.StatusRegister = (ushort)((State.StatusRegister | M68kCpuState.Supervisor) & ~M68kCpuState.Master);
            PushLong(effectiveAddress);
            PushWord((ushort)((format << 12) | ((vector * 4) & 0x0FFF)));
            PushLong(stackedProgramCounter);
            PushWord(savedStatusRegister);
            State.ProgramCounter = ReadLong(State.VectorBaseRegister + ((uint)vector * 4));
            State.M68040PendingFpuExceptions.Complete(pending);
            AddCycles(cycles);
        }

        private bool ShouldFlushM68040JitAfterFallback(uint instructionPc, ushort opcode)
        {
            if (_cpuModel != M68kJitCpuModel.M68040)
            {
                return false;
            }

            if (opcode == 0x4E70)
            {
                return true;
            }

            if ((opcode & 0xFFE0) == 0xF500 || (opcode & 0xFFD8) == 0xF548 || (opcode & 0xFF00) == 0xF400)
            {
                return true;
            }

            if (opcode != 0x4E7B ||
                !TryReadInstructionWord(instructionPc + 2, out var extension))
            {
                return false;
            }

            return IsM68040JitInvalidatingControlRegister(extension & 0x0FFF);
        }

        private static bool IsM68040JitInvalidatingControlRegister(int register)
            => register is 0x002 or 0x003 or 0x004 or 0x005 or 0x006 or 0x007 or 0x802 or 0x806 or 0x807;

        private bool TryReadInstructionWord(uint logicalAddress, out ushort value)
        {
            value = 0;
            if (!TryProbeInstructionAddress(logicalAddress, out var physicalAddress))
            {
                return false;
            }

            physicalAddress = Normalize(physicalAddress);
            try
            {
                if (_bus is IM68kCodeReader codeReader)
                {
                    value = codeReader.ReadHostWord(physicalAddress);
                    return true;
                }

                if (_jitBus != null)
                {
                    value = _jitBus.ReadJitCodeWord(physicalAddress);
                    return true;
                }

                if (_cpuModel == M68kJitCpuModel.M68040 && !_hasStablePhysicalMapping)
                {
                    return false;
                }

                var cycle = State.Cycles;
                value = _bus.ReadWord(physicalAddress, ref cycle, M68kBusAccessKind.CpuInstructionFetch);
                return true;
            }
            catch (Exception ex) when (ex is M68kEmulationException or IndexOutOfRangeException or M68kCodeReadException)
            {
                value = 0;
                return false;
            }
        }

        private IM68kCodeReader CreateTraceCodeReader()
            => _cpuModel == M68kJitCpuModel.M68040 ? new M68040JitCodeReader(this) : _amigaBus!;

        private bool IsJitEligibleInstructionAddress(uint logicalAddress)
        {
            if (_amigaBus == null)
            {
                return false;
            }

            if (_cpuModel != M68kJitCpuModel.M68040)
            {
                return _amigaBus.IsJitCodeAddress(
                    logicalAddress,
                    byteCount: 2,
                    M68kBusAccessKind.CpuInstructionFetch);
            }

            return TryProbeInstructionAddress(logicalAddress, out var physicalAddress) &&
                IsPhysicalJitCodeAddress(physicalAddress, byteCount: 2) &&
                (!_uncachedFastRamTraces || InstructionCacheEnabled ||
                    IsUncachedFastCode(logicalAddress) ||
                    _amigaBus.IsJitReadOnlyCodeAddress(physicalAddress, 2, M68kBusAccessKind.CpuInstructionFetch));
        }

        private bool InstructionCacheEnabled
            => (State.CacheControlRegister & M68040InstructionCacheEnable) != 0;

        private static bool IsUncachedFastCode(uint address)
            => M68020CpuProfile.ClassifyTarget(address) == M68020MemoryTarget.RealFastRam;

        private bool IsPhysicalJitCodeAddress(uint physicalAddress, int byteCount)
            => _amigaBus != null &&
                _amigaBus.IsJitCodeAddress(physicalAddress, byteCount, M68kBusAccessKind.CpuInstructionFetch);

        private bool CanUsePhysicalV2TraceCompilation(uint logicalRoot, int byteCount)
        {
            if (_cpuModel != M68kJitCpuModel.M68040)
            {
                return true;
            }

            if (byteCount <= 0)
            {
                return false;
            }

            for (var offset = 0; offset < byteCount; offset += 2)
            {
                var logical = Normalize(logicalRoot + (uint)offset);
                if (!TryProbeInstructionAddress(logical, out var physical) ||
                    !IsPhysicalJitCodeAddress(physical, byteCount: 2) ||
                    (_uncachedFastRamTraces && !InstructionCacheEnabled &&
                        !IsUncachedFastCode(logical) &&
                        !_amigaBus!.IsJitReadOnlyCodeAddress(physical, 2, M68kBusAccessKind.CpuInstructionFetch)))
                {
                    return false;
                }
            }

            return true;
        }

        private bool CanQueueAsyncTraceCompilation(uint logicalRoot)
        {
            if (_cpuModel != M68kJitCpuModel.M68040)
            {
                return true;
            }

            if (TryReadInstructionWord(logicalRoot, out var opcode) &&
                (opcode & 0xF000) == 0xF000)
            {
                return false;
            }

            return TryProbeInstructionAddress(logicalRoot, out var physical) &&
                Normalize(physical) == Normalize(logicalRoot);
        }

        private bool TryProbeInstructionAddress(
            uint logicalAddress, out uint physicalAddress)
            => TryTranslateM68040Address(
                logicalAddress, M68kBusAccessKind.CpuInstructionFetch, write: false, byteCount: 2,
                out physicalAddress, out _, checkPhysicalMapping: _hasStablePhysicalMapping);

        private bool TryTranslateM68040Address(
            uint logicalAddress,
            M68kBusAccessKind accessKind,
            bool write,
            int byteCount,
            out uint physicalAddress,
            out M68040MmuFault fault,
            bool checkPhysicalMapping = true)
        {
            if (_cpuModel != M68kJitCpuModel.M68040)
            {
                physicalAddress = Normalize(logicalAddress);
                fault = default;
                return true;
            }

            var supervisor = (State.StatusRegister & M68kCpuState.Supervisor) != 0;
            var mmu = State.M68040Mmu;
            if (mmu.DirectIdentityAccessEnabled)
            {
                physicalAddress = logicalAddress;
                fault = default;
            }
            else if (!mmu.TryTranslate(
                logicalAddress,
                accessKind,
                write,
                supervisor,
                _readPhysicalLongForM68040Mmu,
                out physicalAddress,
                out fault))
            {
                return false;
            }

            if (!checkPhysicalMapping || IsM68040PhysicalAddressMapped(physicalAddress, byteCount, accessKind))
            {
                return true;
            }

            var status = 0x0000_0010u |
                (write ? 0x0000_0100u : 0) |
                (supervisor ? 0x0000_0200u : 0);
            fault = new M68040MmuFault(logicalAddress, accessKind, write, status);
            physicalAddress = 0;
            return false;
        }

        private uint ReadPhysicalLongForM68040Mmu(uint physicalAddress)
        {
            var bypass = State.M68040Mmu.BypassTranslation;
            State.M68040Mmu.BypassTranslation = true;
            try
            {
                // A dynamic map can reject a single bus transfer. Only the timed
                // MMU walk may query that map. The JIT reads the descriptor through
                // the host's code peek, without issuing an emulated data read.
                if (_hasStablePhysicalMapping &&
                    !IsM68040PhysicalAddressMapped(physicalAddress, 4, M68kBusAccessKind.CpuDataRead))
                {
                    throw new M68kEmulationException(
                        $"MC68040 MMU table read from unmapped physical address 0x{physicalAddress:X8}.");
                }

                if (_bus is not IM68kJitBus codeBus)
                    throw new M68kEmulationException("MMU compilation requires side-effect-free code access.");
                return ((uint)codeBus.ReadJitCodeWord(Normalize(physicalAddress)) << 16) |
                    codeBus.ReadJitCodeWord(Normalize(physicalAddress + 2));
            }
            finally
            {
                State.M68040Mmu.BypassTranslation = bypass;
            }
        }

        private bool IsM68040PhysicalAddressMapped(
            uint physicalAddress,
            int byteCount,
            M68kBusAccessKind accessKind)
            => _physicalAddressMap == null ||
                _physicalAddressMap.IsCpuPhysicalAddressMapped(physicalAddress, byteCount, accessKind);

        private bool AreM68040PhysicalLongwordsMapped(uint address, int bytes, M68kBusAccessKind kind)
        {
            // Callers have verified alignment and a non-wrapping span. Check
            // the actual transfer width before replacing a sequence with RAM access.
            if (_physicalAddressMap == null)
                return true;

            for (int offset = 0; offset < bytes; offset += 4)
            {
                if (!IsM68040PhysicalAddressMapped(address + (uint)offset, 4, kind))
                    return false;
            }
            return true;
        }

        private sealed class M68kJitHostAdapter : IM68kCodeReader
        {
            private readonly IM68kBus _bus;
            private readonly IM68kJitBus _jitBus;
            private readonly IM68kJitFastMemoryBus? _fastMemoryBus;
            private readonly IM68kJitTimedMemoryBus? _timedMemoryBus;
            private readonly bool _full32BitAddresses;
            private readonly bool _enforceM68000DataAlignment;

            public M68kJitHostAdapter(
                IM68kBus bus,
                IM68kJitBus jitBus,
                IM68kJitFastMemoryBus? fastMemoryBus,
                IM68kJitTimedMemoryBus? timedMemoryBus,
                bool full32BitAddresses,
                bool enforceM68000DataAlignment)
            {
                _bus = bus;
                _jitBus = jitBus;
                _fastMemoryBus = fastMemoryBus;
                _timedMemoryBus = timedMemoryBus;
                _full32BitAddresses = full32BitAddresses;
                _enforceM68000DataAlignment = enforceM68000DataAlignment;
            }

            private uint NormalizeAddress(uint address)
                => _full32BitAddresses ? address : address & 0x00FF_FFFFu;

            private void ValidateM68000DataAlignment(uint address, M68kOperandSize size, bool write)
            {
                if (_enforceM68000DataAlignment &&
                    size != M68kOperandSize.Byte &&
                    (address & 1) != 0)
                {
                    throw new M68kEmulationException(
                        size == M68kOperandSize.Word
                            ? $"Odd MC68000 word {(write ? "write" : "read")} at 0x{address:X8}."
                            : $"Odd MC68000 long {(write ? "write" : "read")} at 0x{address:X8}.");
                }
            }

            public ushort ReadHostWord(uint address)
                => _jitBus.ReadJitCodeWord(NormalizeAddress(address));

            public uint GetCodePageGeneration(uint address)
                => _jitBus.GetJitCodePageGeneration(NormalizeAddress(address));

            public bool CodeRangeGenerationMatches(uint address, int byteCount, uint startGeneration, uint endGeneration)
                => _jitBus.JitCodeRangeGenerationMatches(NormalizeAddress(address), byteCount, startGeneration, endGeneration);

            public bool IsChipRamAddress(uint address)
                => !_jitBus.IsJitCodeAddress(NormalizeAddress(address), 2, M68kBusAccessKind.CpuInstructionFetch);

            public bool IsJitCodeAddress(uint address, int byteCount, M68kBusAccessKind accessKind)
                => _jitBus.IsJitCodeAddress(NormalizeAddress(address), byteCount, accessKind);

            public bool IsJitReadOnlyCodeAddress(uint address, int byteCount, M68kBusAccessKind accessKind)
                => _jitBus.IsJitReadOnlyCodeAddress(NormalizeAddress(address), byteCount, accessKind);

            public bool TryCaptureJitCodeSnapshot(uint root, int maxBytes, out M68kJitCodeSnapshot snapshot)
                => _jitBus.TryCaptureJitCodeSnapshot(NormalizeAddress(root), maxBytes, out snapshot);

            public bool CanCaptureJitCodeSnapshot(uint root, int maxBytes)
                => _jitBus.CanCaptureJitCodeSnapshot(NormalizeAddress(root), maxBytes);

            public bool TryReadJitZeroWaitMemory(uint address, M68kOperandSize size, out uint value)
            {
                if (_fastMemoryBus != null)
                {
                    return _fastMemoryBus.TryReadJitZeroWaitMemory(NormalizeAddress(address), size, out value);
                }

                value = 0;
                return false;
            }

            public bool TryWriteJitZeroWaitMemory(uint address, uint value, M68kOperandSize size)
                => _fastMemoryBus != null &&
                    _fastMemoryBus.TryWriteJitZeroWaitMemory(NormalizeAddress(address), value, size);

            public bool TryGetJitZeroWaitReadMemory(
                uint address,
                int byteCount,
                out byte[] memory,
                out int offset,
                out M68kJitMemoryKind memoryKind)
            {
                if (_fastMemoryBus != null)
                {
                    return _fastMemoryBus.TryGetJitZeroWaitReadMemory(
                        NormalizeAddress(address),
                        byteCount,
                        out memory,
                        out offset,
                        out memoryKind);
                }

                memory = Array.Empty<byte>();
                offset = 0;
                memoryKind = M68kJitMemoryKind.FastRam;
                return false;
            }

            public bool TryGetJitZeroWaitWriteMemory(
                uint address,
                int byteCount,
                out byte[] memory,
                out int offset,
                out M68kJitMemoryKind memoryKind)
            {
                if (_fastMemoryBus != null)
                {
                    return _fastMemoryBus.TryGetJitZeroWaitWriteMemory(
                        NormalizeAddress(address),
                        byteCount,
                        out memory,
                        out offset,
                        out memoryKind);
                }

                memory = Array.Empty<byte>();
                offset = 0;
                memoryKind = M68kJitMemoryKind.FastRam;
                return false;
            }

            public void CompleteJitZeroWaitWrite(uint address, int byteCount)
                => _fastMemoryBus?.CompleteJitZeroWaitWrite(NormalizeAddress(address), byteCount);

            public uint ReadJitSlotAwareMemory(ref long cycle, uint address, M68kOperandSize size)
            {
                address = NormalizeAddress(address);
                ValidateM68000DataAlignment(address, size, write: false);
                if (_timedMemoryBus != null)
                {
                    return _timedMemoryBus.ReadJitTimedMemory(ref cycle, address, size);
                }

                return size switch
                {
                    M68kOperandSize.Byte => _bus.ReadByte(address, ref cycle, M68kBusAccessKind.CpuDataRead),
                    M68kOperandSize.Word => _bus.ReadWord(address, ref cycle, M68kBusAccessKind.CpuDataRead),
                    _ => _bus.ReadLong(address, ref cycle, M68kBusAccessKind.CpuDataRead)
                };
            }

            public void WriteJitSlotAwareMemory(ref long cycle, uint address, uint value, M68kOperandSize size)
            {
                address = NormalizeAddress(address);
                ValidateM68000DataAlignment(address, size, write: true);
                if (_timedMemoryBus != null)
                {
                    _timedMemoryBus.WriteJitTimedMemory(ref cycle, address, value, size);
                    return;
                }

                if (size == M68kOperandSize.Byte)
                {
                    _bus.WriteByte(address, (byte)value, ref cycle, M68kBusAccessKind.CpuDataWrite);
                }
                else if (size == M68kOperandSize.Word)
                {
                    _bus.WriteWord(address, (ushort)value, ref cycle, M68kBusAccessKind.CpuDataWrite);
                }
                else
                {
                    _bus.WriteLong(address, value, ref cycle, M68kBusAccessKind.CpuDataWrite);
                }
            }

            public bool TryReadJitMaxSpeedDeviceRegister(uint address, M68kOperandSize size, out uint value)
            {
                if (_timedMemoryBus != null)
                {
                    return _timedMemoryBus.TryReadJitMaxSpeedDeviceRegister(NormalizeAddress(address), size, out value);
                }

                value = 0;
                return false;
            }

            public bool TryWriteJitMaxSpeedColorRegister(uint address, uint value, M68kOperandSize size, long cycle)
                => _timedMemoryBus != null &&
                    _timedMemoryBus.TryWriteJitMaxSpeedDeviceRegister(NormalizeAddress(address), value, size, cycle);
        }

        private sealed class M68040JitCodeReader : IM68kCodeReader
        {
            private readonly M68kJitCore _owner;

            public M68040JitCodeReader(M68kJitCore owner)
            {
                _owner = owner;
            }

            public ushort ReadHostWord(uint address)
            {
                if (_owner.TryReadInstructionWord(address, out var value))
                {
                    return value;
                }

                throw M68kCodeReadException.Instance;
            }
        }

        private bool ExecuteStoppedInstruction(
            IM68kInstructionBoundary boundary,
            long? targetCycle,
            out long fastForwardedCycles)
        {
            fastForwardedCycles = 0;
            if (targetCycle.HasValue &&
                boundary is IM68kStoppedCpuFastForwardBoundary stoppedBoundary)
            {
                return stoppedBoundary.TryFastForwardStoppedInstruction(
                    State,
                    targetCycle.Value,
                    out fastForwardedCycles);
            }

            if (!boundary.BeforeInstruction())
            {
                return false;
            }

            var previousCycle = State.Cycles;
            State.Cycles++;
            boundary.AfterInstruction(previousCycle, State.Cycles);
            _counters.FallbackInstructions++;
            RecordFallbackAttribution(Normalize(State.ProgramCounter), opcodeAvailable: false, opcode: 0, M68kJitFallbackReason.Stopped);
            return true;
        }

        private void ObserveHotRoot(uint pc)
        {
            // General traces cannot dispatch in this translation context.
            // Mapped Fast RAM loop promotion observes its own backedges.
            if (UsesM68040TranslationDispatch || _amigaBus == null ||
                !CanUseJitForCacheState(pc) ||
                _traces.ContainsKey(pc) ||
                !IsJitEligibleInstructionAddress(pc))
            {
                return;
            }

            if (_blacklist.TryGetValue(pc, out var remaining))
            {
                remaining--;
                if (remaining <= 0)
                {
                    _blacklist.Remove(pc);
                }
                else
                {
                    _blacklist[pc] = remaining;
                }

                return;
            }

            _hotCounters.TryGetValue(pc, out var count);
            count++;
            if (count < CompileThreshold)
            {
                _hotCounters[pc] = count;
                return;
            }

            _hotCounters.Remove(pc);
            if (_asyncJitEnabled && CanQueueAsyncTraceCompilation(pc))
            {
                if (TryQueueAsyncTraceCompilation(
                    pc,
                    V2TraceTier.Tier0,
                    M68kJitCompileReason.HotRoot,
                    count + CompileThreshold,
                    branchPressurePromotion: false))
                {
                    return;
                }

                if (!_asyncJitSyncFallbackEnabled)
                {
                    _blacklist[pc] = BlacklistHits;
                    _counters.BlacklistCount++;
                    return;
                }
            }

            if (!TryCompileTrace(pc, out var trace))
            {
                _blacklist[pc] = BlacklistHits;
                _counters.BlacklistCount++;
                return;
            }

            AddTrace(trace);
            _counters.CompiledTraces++;
        }

        private bool TryCompileTrace(uint root, out TraceEntry trace)
            => TryCompileTrace(root, M68kJitCompileReason.HotRoot, out trace);

        private bool TryCompileTrace(uint root, M68kJitCompileReason reason, out TraceEntry trace)
        {
            trace = TraceEntry.Empty;
            var allocationStart = GC.GetAllocatedBytesForCurrentThread();
            var compileStart = Stopwatch.GetTimestamp();
            if (!CanUseJitForCacheState(root))
            {
                RecordSynchronousCompileTelemetry(compileStart, allocationStart);
                return false;
            }

            if (!TryCreateTraceCompilationPlan(
                root,
                V2TraceTier.Tier0,
                reason,
                out var plan))
            {
                RecordSynchronousCompileTelemetry(compileStart, allocationStart);
                return false;
            }

            trace = CompileTraceFromPlan(plan);
            RecordTracePlanCompiledCounters(plan);
            SeedTraceSuccessorHotCounters(plan);
            RecordSynchronousCompileTelemetry(compileStart, allocationStart);
            return true;
        }

        private void RecordSynchronousCompileTelemetry(long compileStartTimestamp, long allocationStartBytes)
        {
            _counters.SynchronousCompileMilliseconds += (long)Stopwatch.GetElapsedTime(compileStartTimestamp).TotalMilliseconds;
            _counters.SynchronousCompileAllocatedBytes += Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocationStartBytes);
        }

        private bool TryCreateTraceCompilationPlan(
            uint root,
            V2TraceTier tier,
            M68kJitCompileReason reason,
            out M68kTraceCompilationPlan plan)
        {
            plan = default;
            if (_amigaBus == null || !IsJitEligibleInstructionAddress(root))
            {
                return false;
            }

            var codeReader = CreateTraceCodeReader();
            Span<M68kDecodedInstruction> instructions = stackalloc M68kDecodedInstruction[MaxTraceInstructions];
            var count = 0;
            var pc = root;
            var byteCount = 0;
            while (count < MaxTraceInstructions && byteCount < MaxTraceBytes)
            {
                if (!IsJitEligibleInstructionAddress(pc))
                {
                    break;
                }

                if (!M68kDecoder.TryDecode(codeReader, pc, out var instruction, out var decodeReason, _cpuModel))
                {
                    CountBailout(decodeReason);
                    break;
                }

                if (byteCount + instruction.Length > MaxTraceBytes)
                {
                    break;
                }

                instructions[count++] = instruction;
                byteCount += instruction.Length;
                if (instruction.StopsTrace)
                {
                    break;
                }

                pc = Normalize(pc + (uint)instruction.Length);
            }

            if (count == 0)
            {
                return false;
            }

            var traceInstructions = CopyDecodedInstructions(instructions[..count]);
            var pureCpuBatchEligible = IsPureCpuBatchEligible(traceInstructions);
            var v2Trace = _v2Enabled &&
                    CanUsePhysicalV2TraceCompilation(root, byteCount) &&
                    TryCreateV2TracePlan(root, tier, out var compiledV2Trace)
                ? compiledV2Trace
                : default;
            if (_cpuModel == M68kJitCpuModel.M68040 && _v2Enabled && v2Trace.IsEmpty)
            {
                return false;
            }

            var guardStart = root;
            var guardEnd = Normalize(root + (uint)byteCount);
            if (!v2Trace.IsEmpty)
            {
                ExtendCodeRange(ref guardStart, ref guardEnd, v2Trace.CodeStart, v2Trace.ByteLength);
            }

            var guardByteLength = GetCodeRangeByteLength(guardStart, guardEnd);
            var codeWords = CaptureTraceWords(guardStart, guardByteLength);
            var instructionKindPrefixes = CaptureTraceInstructionKindPrefixes(traceInstructions);
            var startGeneration = _amigaBus.GetCodePageGeneration(guardStart);
            var endGeneration = _amigaBus.GetCodePageGeneration(Normalize(guardStart + (uint)guardByteLength - 1u));
            var compilationOptions = CreateTraceCompilationOptions(root, reason);
            plan = new M68kTraceCompilationPlan(
                root,
                tier,
                reason,
                guardStart,
                guardByteLength,
                startGeneration,
                endGeneration,
                codeWords,
                traceInstructions,
                pureCpuBatchEligible,
                instructionKindPrefixes,
                v2Trace,
                SelectTraceDelegatePolicy(compilationOptions, reason, v2Trace),
                _v2BusGraphEnabled,
                compilationOptions.CpuModel == M68kJitCpuModel.M68000,
                compilationOptions.M68040TranslationChecksEnabled,
                compilationOptions.M68040DirectRamEnabled,
                compilationOptions.GuardCodeWrites,
                compilationOptions.MinimalCycleTiming,
                compilationOptions.M68040MmuGeneration);
            return true;
        }

        private static TraceEntry CompileTraceFromPlan(M68kTraceCompilationPlan plan)
        {
            var compileV2Only = plan.DelegatePolicy == M68kTraceDelegatePolicy.V2Only;
            var compiled = compileV2Only
                ? null
                : Compile(
                    plan.Root,
                    plan.TraceInstructions,
                    emitBoundaryCalls: true,
                    guardM68000Alignment: plan.M68000MemoryHelpers,
                    pinM68000Registers: false,
                    reportM68040TransferFaults: !plan.M68000MemoryHelpers);
            var pureCompiled = !compileV2Only && plan.PureCpuBatchEligible
                ? Compile(
                    plan.Root,
                    plan.TraceInstructions,
                    emitBoundaryCalls: false,
                    guardM68000Alignment: plan.M68000MemoryHelpers,
                    pinM68000Registers: plan.M68000MemoryHelpers,
                    reportM68040TransferFaults: false)
                : null;
            var v2Compiled = plan.V2Trace.IsEmpty
                ? null
                : CompileV2(
                    plan.Root,
                    plan.V2Trace.Tier,
                    plan.V2Trace.Instructions,
                    plan.V2Trace.CodeStart,
                    plan.V2Trace.ByteLength,
                    plan.V2Trace.PureCpuBatchEligible,
                    plan.V2Trace.FastReadOnlyBatchEligible,
                    plan.V2BusGraphEnabled,
                    plan.M68000MemoryHelpers,
                    plan.M68040TranslationChecksEnabled,
                    plan.M68040DirectRamEnabled,
                    plan.GuardCodeWrites,
                    plan.MinimalCycleTiming);
            return new TraceEntry(
                plan.Root,
                plan.CodeStart,
                plan.ByteLength,
                plan.StartGeneration,
                plan.EndGeneration,
                plan.CodeWords,
                plan.InstructionKindPrefixes,
                compiled,
                plan.PureCpuBatchEligible,
                pureCompiled,
                v2Compiled,
                plan.V2Trace.Tier,
                plan.V2Trace.InstructionCount,
                plan.V2Trace.HasInternalLoop,
                plan.V2Trace.PureCpuBatchEligible,
                plan.M68000MemoryHelpers ? GetM68000V2PipelineMode(
                    plan.V2Trace.Instructions,
                    plan.V2Trace.PureCpuBatchEligible,
                    plan.V2Trace.HasInternalLoop) : M68000V2PipelineMode.Discard,
                plan.M68040TranslationChecksEnabled,
                plan.M68040MmuGeneration);
        }

        private void SeedTraceSuccessorHotCounters(M68kTraceCompilationPlan plan)
        {
            if (_cpuModel != M68kJitCpuModel.M68000 ||
                CompileThreshold <= 1 ||
                plan.TraceInstructions.Length == 0)
            {
                return;
            }

            var last = plan.TraceInstructions[^1];
            switch (last.Operation)
            {
                case M68kJitOperation.Bra:
                case M68kJitOperation.Bsr:
                    SeedHotCounterForLikelySuccessor(GetBranchTarget(last));
                    break;

                case M68kJitOperation.Bcc:
                case M68kJitOperation.Dbcc:
                    SeedHotCounterForLikelySuccessor(GetBranchTarget(last));
                    SeedHotCounterForLikelySuccessor(GetInstructionFallthrough(last));
                    break;
            }
        }

        private void SeedHotCounterForLikelySuccessor(uint target)
        {
            target = Normalize(target);
            if (!CanUseJitForCacheState(target) ||
                !IsJitEligibleInstructionAddress(target) ||
                _traces.ContainsKey(target) ||
                _blacklist.ContainsKey(target))
            {
                return;
            }

            _hotCounters.TryGetValue(target, out var count);
            if (count < CompileThreshold - 1)
            {
                _hotCounters[target] = CompileThreshold - 1;
            }
        }

        private static M68kTraceDelegatePolicy SelectTraceDelegatePolicy(
            M68kTraceCompilationOptions options,
            M68kJitCompileReason reason,
            V2TracePlan v2Trace)
        {
            if (v2Trace.IsEmpty)
            {
                return M68kTraceDelegatePolicy.Default;
            }

            if (options.CpuModel == M68kJitCpuModel.M68000)
            {
                return M68kTraceDelegatePolicy.Default;
            }

            if (options.CpuModel == M68kJitCpuModel.M68040 ||
                reason is M68kJitCompileReason.Handoff or
                M68kJitCompileReason.GraphHole or
                M68kJitCompileReason.BranchPressure)
            {
                return M68kTraceDelegatePolicy.V2Only;
            }

            return IsM68000PureCpuV2TraceCompilation(options, v2Trace)
                ? M68kTraceDelegatePolicy.V2Only
                : M68kTraceDelegatePolicy.Default;
        }

        private static bool IsM68000PureCpuV2TraceCompilation(
            M68kTraceCompilationOptions options,
            V2TracePlan v2Trace)
        {
            if (options.CpuModel != M68kJitCpuModel.M68000 || !options.V2Enabled)
            {
                return false;
            }

            // Preserve the explicit legacy pure-graph preset. With the production
            // graph enabled, the trace plan provides the stronger no-bus-edge proof.
            return (!options.V2MemoryReadEnabled &&
                    !options.V2BusAccessEnabled &&
                    !options.V2FastReadEnabled &&
                    !options.V2BusGraphEnabled) ||
                (options.V2BusGraphEnabled && v2Trace.PureCpuBatchEligible);
        }

        private static void PrepareTraceEntry(TraceEntry trace)
        {
            if (trace.Compiled != null)
            {
                PrepareCompiledTrace(trace.Compiled);
            }

            if (trace.PureCompiled != null)
            {
                PrepareCompiledTrace(trace.PureCompiled);
            }

            if (trace.V2Compiled != null)
            {
                PrepareCompiledTrace(trace.V2Compiled);
            }
        }

        private static void PrepareCompiledTrace(CompiledTrace trace)
        {
            try
            {
                RuntimeHelpers.PrepareDelegate(trace);
            }
            catch (PlatformNotSupportedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void RecordTracePlanCompiledCounters(M68kTraceCompilationPlan plan)
        {
            if (plan.DelegatePolicy != M68kTraceDelegatePolicy.V2Only)
            {
                _counters.ClassicTraceMethodsCompiled++;
                if (plan.PureCpuBatchEligible)
                {
                    _counters.PureClassicTraceMethodsCompiled++;
                }
            }

            if (!plan.V2Trace.IsEmpty)
            {
                RecordV2CompiledTrace(plan.V2Trace.Tier);
                foreach (var instruction in plan.V2Trace.Instructions)
                {
                    if (instruction.Operation is
                        M68kJitOperation.M68040Fbcc or
                        M68kJitOperation.M68040Fdbcc or
                        M68kJitOperation.M68040Fscc or
                        M68kJitOperation.M68040Ftrapcc)
                    {
                        _counters.M68040NativeFpuConditionSites++;
                    }
                }

                if (plan.V2Trace.WorkerGraphExpanded)
                {
                    _counters.V2WorkerExpandedGraphs++;
                    _counters.V2WorkerExpandedGraphInstructions += plan.V2Trace.InstructionCount;
                    _counters.V2WorkerExpandedGraphBytes += plan.V2Trace.ByteLength;
                }

                QueueV2ExternalHandoffTargets(plan);
            }
        }

        private void QueueV2ExternalHandoffTargets(M68kTraceCompilationPlan plan)
        {
            if (!_asyncJitEnabled ||
                _amigaBus == null ||
                plan.V2Trace.IsEmpty ||
                plan.V2Trace.ExternalHandoffTargets == null ||
                plan.V2Trace.ExternalHandoffTargets.Length == 0)
            {
                return;
            }

            var queued = 0;
            foreach (var rawTarget in plan.V2Trace.ExternalHandoffTargets)
            {
                var target = Normalize(rawTarget);
                if (target == Normalize(plan.Root) ||
                    _v2DisabledRoots.Contains(target) ||
                    _amigaBus.IsChipRamAddress(target))
                {
                    continue;
                }

                if (_traces.TryGetValue(target, out var existing))
                {
                    if (TryValidateTraceGeneration(target, ref existing) &&
                        IsV2GraphHoleTargetChainable(existing))
                    {
                        CacheV2HandoffTrace(plan.Root, target, existing);
                    }

                    continue;
                }

                if (!M68kDecoder.TryDecode(_amigaBus, target, out var instruction, out _, _cpuModel) ||
                    !IsV2Instruction(instruction, out _))
                {
                    continue;
                }

                var handoffPressure = IncrementV2HandoffQueuePressure(target);
                if (TryQueueAsyncTraceCompilation(
                    target,
                    V2TraceTier.Tier0,
                    M68kJitCompileReason.Handoff,
                    CompileThreshold * 16 +
                        plan.V2Trace.InstructionCount * 16 +
                        Math.Min(handoffPressure, 4096) * 64,
                    branchPressurePromotion: false,
                    out var queueResult) &&
                    queueResult is
                        M68kAsyncJitQueueResult.Queued or
                        M68kAsyncJitQueueResult.DedupedPending or
                        M68kAsyncJitQueueResult.DedupedCompiling)
                {
                    queued++;
                    if (queued >= V2MaxExternalHandoffPrequeues)
                    {
                        return;
                    }
                }
            }
        }

        private static bool TryCreateTraceCompilationPlanFromSnapshot(
            M68kTraceCompilationInput input,
            out M68kTraceCompilationPlan plan)
        {
            plan = default;
            if (input.Snapshot.IsEmpty)
            {
                return false;
            }

            var reader = new M68kSnapshotCodeReader(input.Snapshot);
            Span<M68kDecodedInstruction> instructions = stackalloc M68kDecodedInstruction[MaxTraceInstructions];
            var count = 0;
            var pc = input.Root;
            var byteCount = 0;
            while (count < MaxTraceInstructions && byteCount < MaxTraceBytes)
            {
                if (!reader.ContainsRange(pc, 2) ||
                    !M68kDecoder.TryDecode(reader, pc, out var instruction, out _, input.Options.CpuModel))
                {
                    break;
                }

                if (byteCount + instruction.Length > MaxTraceBytes ||
                    !reader.ContainsRange(instruction.ProgramCounter, instruction.Length))
                {
                    break;
                }

                instructions[count++] = instruction;
                byteCount += instruction.Length;
                if (instruction.StopsTrace)
                {
                    break;
                }

                pc = Normalize(pc + (uint)instruction.Length);
            }

            if (count == 0)
            {
                return false;
            }

            var traceInstructions = CopyDecodedInstructions(instructions[..count]);
            var pureCpuBatchEligible = IsPureCpuBatchEligible(traceInstructions);
            var v2Trace = input.Options.V2Enabled &&
                TryCreateV2TracePlanFromSnapshot(reader, input.Root, input.Tier, input.Options, out var compiledV2Trace)
                    ? compiledV2Trace
                    : default;
            if (input.Options.CpuModel == M68kJitCpuModel.M68040 && v2Trace.IsEmpty)
            {
                return false;
            }

            var guardStart = input.Root;
            var guardEnd = Normalize(input.Root + (uint)byteCount);
            if (!v2Trace.IsEmpty)
            {
                ExtendCodeRange(ref guardStart, ref guardEnd, v2Trace.CodeStart, v2Trace.ByteLength);
            }

            var guardByteLength = GetCodeRangeByteLength(guardStart, guardEnd);
            if (!reader.ContainsRange(guardStart, guardByteLength) ||
                !reader.TryCaptureWords(guardStart, guardByteLength, out var codeWords) ||
                !reader.TryGetGeneration(guardStart, out var startGeneration) ||
                !reader.TryGetGeneration(Normalize(guardStart + (uint)guardByteLength - 1u), out var endGeneration))
            {
                return false;
            }

            var instructionKindPrefixes = CaptureTraceInstructionKindPrefixes(traceInstructions);
            plan = new M68kTraceCompilationPlan(
                input.Root,
                input.Tier,
                input.Reason,
                guardStart,
                guardByteLength,
                startGeneration,
                endGeneration,
                codeWords,
                traceInstructions,
                pureCpuBatchEligible,
                instructionKindPrefixes,
                v2Trace,
                SelectTraceDelegatePolicy(input.Options, input.Reason, v2Trace),
                input.Options.V2BusGraphEnabled,
                input.Options.CpuModel == M68kJitCpuModel.M68000,
                input.Options.M68040TranslationChecksEnabled,
                input.Options.M68040DirectRamEnabled,
                input.Options.GuardCodeWrites,
                input.Options.MinimalCycleTiming,
                input.Options.M68040MmuGeneration);
            return true;
        }

        private static bool TryCreateV2PromotionCompilationPlanFromSnapshot(
            M68kV2PromotionCompilationInput input,
            out M68kV2PromotionCompilationPlan plan)
        {
            plan = default;
            if (input.Snapshot.IsEmpty ||
                !input.Options.V2Enabled)
            {
                return false;
            }

            var reader = new M68kSnapshotCodeReader(input.Snapshot);
            if (!TryCreateV2TracePlanFromSnapshot(reader, input.Root, input.Tier, input.Options, out var v2Trace))
            {
                return false;
            }

            if (input.FusionEdge is { } edge && !IsFastRamFusionPlan(input.Root, v2Trace, edge))
                return false;

            var codeStart = input.CurrentCodeStart;
            var codeEnd = Normalize(input.CurrentCodeStart + (uint)input.CurrentByteLength);
            ExtendCodeRange(ref codeStart, ref codeEnd, v2Trace.CodeStart, v2Trace.ByteLength);
            var byteLength = GetCodeRangeByteLength(codeStart, codeEnd);
            if (!reader.ContainsRange(codeStart, byteLength) ||
                !reader.TryCaptureWords(codeStart, byteLength, out var codeWords) ||
                !reader.TryGetGeneration(codeStart, out var startGeneration) ||
                !reader.TryGetGeneration(Normalize(codeStart + (uint)byteLength - 1u), out var endGeneration))
            {
                return false;
            }

            plan = new M68kV2PromotionCompilationPlan(
                input.Root,
                input.Tier,
                codeStart,
                byteLength,
                startGeneration,
                endGeneration,
                codeWords,
                v2Trace,
                input.Options.V2BusGraphEnabled,
                input.Options.CpuModel == M68kJitCpuModel.M68000,
                input.Options.M68040TranslationChecksEnabled,
                input.Options.M68040DirectRamEnabled,
                input.Options.GuardCodeWrites,
                input.Options.MinimalCycleTiming,
                input.Options.M68040MmuGeneration);
            return true;
        }

        private static bool TryCreateV2TracePlanFromSnapshot(
            M68kSnapshotCodeReader reader,
            uint root,
            V2TraceTier tier,
            M68kTraceCompilationOptions options,
            out V2TracePlan trace)
        {
            trace = default;
            if (!options.V2Enabled)
            {
                return false;
            }

            var collectionTier = GetWorkerGraphExpansionTier(tier, options);
            if (!TryCollectV2InstructionsFromSnapshot(
                reader,
                root,
                collectionTier,
                options,
                out var instructions,
                out var codeStart,
                out var byteLength,
                out var hasInternalLoop,
                out var pureCpuBatchEligible,
                out var fastReadOnlyBatchEligible,
                out var externalHandoffTargets))
            {
                return false;
            }

            trace = new V2TracePlan(
                collectionTier,
                instructions,
                codeStart,
                byteLength,
                hasInternalLoop,
                pureCpuBatchEligible,
                fastReadOnlyBatchEligible,
                externalHandoffTargets,
                workerGraphExpanded: collectionTier != tier);
            return true;
        }

        private static bool TryCollectV2InstructionsFromSnapshot(
            M68kSnapshotCodeReader reader,
            uint root,
            V2TraceTier tier,
            M68kTraceCompilationOptions options,
            out M68kDecodedInstruction[] instructions,
            out uint codeStart,
            out int byteLength,
            out bool hasInternalLoop,
            out bool pureCpuBatchEligible,
            out bool fastReadOnlyBatchEligible,
            out uint[] externalHandoffTargets)
        {
            instructions = Array.Empty<M68kDecodedInstruction>();
            codeStart = root;
            byteLength = 0;
            hasInternalLoop = false;
            pureCpuBatchEligible = true;
            fastReadOnlyBatchEligible = false;
            externalHandoffTargets = Array.Empty<uint>();
            var (maxInstructions, maxBytes) = GetV2TierLimits(tier);
            var collectCalls = options.CpuModel == M68kJitCpuModel.M68000
                ? options.V2BusAccessEnabled && options.V2BusGraphEnabled
                : options.GuardCodeWrites && tier == V2TraceTier.Tier3;
            var collected = new Dictionary<uint, M68kDecodedInstruction>();
            var queued = new HashSet<uint>();
            List<uint>? externalTargets = null;
            var work = new Queue<uint>();
            var codeEnd = root;
            var hasBranch = false;
            var hasBusAccess = false;
            var hasFastReadOnlyAccess = false;
            var canCollectBusGraph = options.V2BusAccessEnabled && options.V2BusGraphEnabled;
            EnqueueV2GraphAddress(root, codeStart, codeEnd, maxBytes, work, queued);
            while (work.Count > 0 && collected.Count < maxInstructions)
            {
                var pc = work.Dequeue();
                if (collected.ContainsKey(pc))
                {
                    continue;
                }

                while (collected.Count < maxInstructions)
                {
                    if (collected.ContainsKey(pc))
                    {
                        break;
                    }

                    if (!reader.ContainsRange(pc, 2) ||
                        !M68kDecoder.TryDecode(reader, pc, out var instruction, out _, options.CpuModel))
                    {
                        if (collected.Count == 0)
                        {
                            return false;
                        }

                        break;
                    }

                    if (!reader.ContainsRange(instruction.ProgramCounter, instruction.Length) ||
                        !TryExtendV2CodeRange(
                            codeStart,
                            codeEnd,
                            instruction.ProgramCounter,
                            instruction.Length,
                            maxBytes,
                            out var candidateCodeStart,
                            out var candidateCodeEnd))
                    {
                        if (collected.Count == 0)
                        {
                            return false;
                        }

                        break;
                    }

                    if (!IsV2Instruction(instruction, options, out _))
                    {
                        if (collected.Count == 0)
                        {
                            return false;
                        }

                        break;
                    }

                    if (collectCalls && instruction.Operation == M68kJitOperation.Bsr)
                    {
                        collected.Add(pc, instruction);
                        codeStart = candidateCodeStart;
                        codeEnd = candidateCodeEnd;
                        hasBusAccess = true;
                        EnqueueV2GraphAddress(GetBranchTarget(instruction), codeStart, codeEnd, maxBytes, work, queued);
                        EnqueueV2GraphAddress(GetInstructionFallthrough(instruction), codeStart, codeEnd, maxBytes, work, queued);
                        break;
                    }

                    if (IsV2TerminalBusControlInstruction(instruction))
                    {
                        if (hasBranch && !canCollectBusGraph)
                        {
                            break;
                        }

                        collected.Add(pc, instruction);
                        codeStart = candidateCodeStart;
                        codeEnd = candidateCodeEnd;
                        hasBusAccess = true;
                        break;
                    }

                    if (IsV2BranchInstruction(instruction))
                    {
                        if (hasBusAccess && !canCollectBusGraph)
                        {
                            break;
                        }

                        collected.Add(pc, instruction);
                        codeStart = candidateCodeStart;
                        codeEnd = candidateCodeEnd;
                        hasBranch = true;
                        if (instruction.Operation == M68kJitOperation.Jmp)
                        {
                            break;
                        }

                        var target = GetBranchTarget(instruction);
                        if (reader.ContainsRange(target, 2) &&
                            CanIncludeV2GraphAddress(codeStart, codeEnd, target, maxBytes))
                        {
                            hasInternalLoop |= target <= instruction.ProgramCounter;
                            EnqueueV2GraphAddress(target, codeStart, codeEnd, maxBytes, work, queued);
                        }
                        else
                        {
                            AddV2ExternalHandoffTarget(ref externalTargets, target);
                        }

                        if (instruction.Operation is M68kJitOperation.Bcc or M68kJitOperation.Dbcc or
                            M68kJitOperation.M68040Fbcc or M68kJitOperation.M68040Fdbcc)
                        {
                            var fallthrough = Normalize(instruction.ProgramCounter + (uint)instruction.Length);
                            if (reader.ContainsRange(fallthrough, 2) &&
                                CanIncludeV2GraphAddress(codeStart, codeEnd, fallthrough, maxBytes))
                            {
                                EnqueueV2GraphAddress(fallthrough, codeStart, codeEnd, maxBytes, work, queued);
                            }
                            else
                            {
                                AddV2ExternalHandoffTarget(ref externalTargets, fallthrough);
                            }
                        }

                        break;
                    }

                    var instructionPure = IsV2PureCpuInstruction(instruction);
                    var instructionFastReadOnly = !options.V2BusAccessEnabled &&
                        options.V2FastReadEnabled &&
                        IsV2FastReadOnlyBatchInstruction(instruction) &&
                        ((!hasFastReadOnlyAccess && collected.Count == 0) ||
                            IsV2PcIndexFastReadOnlyBatchInstruction(instruction));
                    if (instructionFastReadOnly)
                    {
                        hasFastReadOnlyAccess = true;
                    }

                    if (!instructionPure && !instructionFastReadOnly)
                    {
                        if (hasBranch && !canCollectBusGraph)
                        {
                            break;
                        }

                        hasBusAccess = true;
                    }

                    collected.Add(pc, instruction);
                    codeStart = candidateCodeStart;
                    codeEnd = candidateCodeEnd;

                    pc = Normalize(pc + (uint)instruction.Length);
                    if (!reader.ContainsRange(pc, 2) ||
                        !CanIncludeV2GraphAddress(codeStart, codeEnd, pc, maxBytes))
                    {
                        break;
                    }
                }
            }

            if (collected.Count == 0)
            {
                return false;
            }

            instructions = CopyAndSortV2GraphInstructions(root, collected.Values, collected.Count);

            byteLength = GetCodeRangeByteLength(codeStart, codeEnd);
            pureCpuBatchEligible = !hasBusAccess;
            fastReadOnlyBatchEligible = pureCpuBatchEligible && hasFastReadOnlyAccess;
            externalHandoffTargets = externalTargets?.ToArray() ?? Array.Empty<uint>();
            return !hasBusAccess || options.V2BusAccessEnabled;
        }

        private void RecordTraceInstructionKinds(TraceEntry trace, int executed)
        {
            var prefixes = trace.InstructionKindPrefixes;
            executed = Math.Clamp(executed, 0, (prefixes.Length / TraceInstructionKindPrefixStride) - 1);
            var index = executed * TraceInstructionKindPrefixStride;
            _counters.DirectIlInstructions += prefixes[index + DirectInstructionPrefixOffset];
            _counters.HelperIlInstructions += prefixes[index + HelperInstructionPrefixOffset];
            _counters.DirectCpuIlInstructions += prefixes[index + DirectCpuInstructionPrefixOffset];
            _counters.DirectMemoryIlInstructions += prefixes[index + DirectMemoryInstructionPrefixOffset];
            _counters.SpecializedHelperIlInstructions += prefixes[index + SpecializedHelperInstructionPrefixOffset];
        }

        private bool TraceCodeWordsMatch(TraceEntry trace)
        {
            if (_amigaBus == null)
            {
                return true;
            }

            var address = trace.CodeStart;
            for (var i = 0; i < trace.CodeWords.Length; i++)
            {
                if (_amigaBus.ReadHostWord(address) != trace.CodeWords[i])
                {
                    return false;
                }

                address = Normalize(address + 2);
            }

            return true;
        }

        private ushort[] CaptureTraceWords(uint root, int byteLength)
        {
            if (_amigaBus == null)
            {
                return Array.Empty<ushort>();
            }

            var wordCount = (byteLength + 1) / 2;
            var words = new ushort[wordCount];
            var address = root;
            for (var i = 0; i < words.Length; i++)
            {
                if (_cpuModel == M68kJitCpuModel.M68040)
                {
                    if (!TryReadInstructionWord(address, out words[i]))
                    {
                        return Array.Empty<ushort>();
                    }
                }
                else
                {
                    words[i] = _amigaBus.ReadHostWord(address);
                }

                address = Normalize(address + 2);
            }

            return words;
        }

        private static M68kDecodedInstruction[] CopyDecodedInstructions(ReadOnlySpan<M68kDecodedInstruction> instructions)
        {
            if (instructions.Length == 0)
            {
                return Array.Empty<M68kDecodedInstruction>();
            }

            var result = new M68kDecodedInstruction[instructions.Length];
            instructions.CopyTo(result);
            return result;
        }

        private TraceEntry RefreshTraceGenerations(TraceEntry trace)
        {
            if (_amigaBus == null)
            {
                return trace;
            }

            return trace.WithGenerations(
                _amigaBus.GetCodePageGeneration(trace.CodeStart),
                _amigaBus.GetCodePageGeneration(Normalize(trace.CodeStart + (uint)trace.ByteLength - 1u)));
        }

        private static int[] CaptureTraceInstructionKindPrefixes(ReadOnlySpan<M68kDecodedInstruction> instructions)
        {
            var prefixes = new int[(instructions.Length + 1) * TraceInstructionKindPrefixStride];
            for (var i = 0; i < instructions.Length; i++)
            {
                var sourceIndex = i * TraceInstructionKindPrefixStride;
                var targetIndex = sourceIndex + TraceInstructionKindPrefixStride;
                prefixes[targetIndex + DirectInstructionPrefixOffset] = prefixes[sourceIndex + DirectInstructionPrefixOffset];
                prefixes[targetIndex + HelperInstructionPrefixOffset] = prefixes[sourceIndex + HelperInstructionPrefixOffset];
                prefixes[targetIndex + DirectCpuInstructionPrefixOffset] = prefixes[sourceIndex + DirectCpuInstructionPrefixOffset];
                prefixes[targetIndex + DirectMemoryInstructionPrefixOffset] = prefixes[sourceIndex + DirectMemoryInstructionPrefixOffset];
                prefixes[targetIndex + SpecializedHelperInstructionPrefixOffset] = prefixes[sourceIndex + SpecializedHelperInstructionPrefixOffset];
                switch (M68kOperationEmitter.GetInstructionKind(instructions[i]))
                {
                    case M68kIlInstructionKind.DirectCpu:
                        prefixes[targetIndex + DirectInstructionPrefixOffset]++;
                        prefixes[targetIndex + DirectCpuInstructionPrefixOffset]++;
                        break;
                    case M68kIlInstructionKind.DirectMemory:
                        prefixes[targetIndex + DirectInstructionPrefixOffset]++;
                        prefixes[targetIndex + DirectMemoryInstructionPrefixOffset]++;
                        break;
                    case M68kIlInstructionKind.SpecializedHelper:
                        prefixes[targetIndex + DirectInstructionPrefixOffset]++;
                        prefixes[targetIndex + SpecializedHelperInstructionPrefixOffset]++;
                        break;
                    default:
                        prefixes[targetIndex + HelperInstructionPrefixOffset]++;
                        break;
                }
            }

            return prefixes;
        }

        private static bool IsPureCpuBatchEligible(ReadOnlySpan<M68kDecodedInstruction> instructions)
        {
            for (var i = 0; i < instructions.Length; i++)
            {
                if (!IsPureCpuInstruction(instructions[i]))
                {
                    return false;
                }
            }

            return instructions.Length > 0;
        }

        private static bool IsPureCpuInstruction(M68kDecodedInstruction instruction)
        {
            return M68kOperationEmitter.CanEmitPureCpuBatch(instruction);
        }

        private void CountBailout(M68kJitBailoutReason reason)
        {
            switch (reason)
            {
                case M68kJitBailoutReason.UnsupportedEa:
                    _counters.UnsupportedEa++;
                    break;
                case M68kJitBailoutReason.HostTrap:
                    _counters.HostTrapBailouts++;
                    break;
                case M68kJitBailoutReason.SystemInstruction:
                    _counters.SystemInstructionBailouts++;
                    break;
                case M68kJitBailoutReason.ExceptionInstruction:
                    _counters.ExceptionInstructionBailouts++;
                    break;
                default:
                    _counters.UnsupportedOpcode++;
                    break;
            }
        }

        private static readonly MethodInfo SetCompiledInstructionsBeforeFaultMethod =
            typeof(M68040MmuFaultException).GetProperty(nameof(M68040MmuFaultException.CompiledInstructionsBeforeFault),
                BindingFlags.Instance | BindingFlags.NonPublic)!.SetMethod!;
        private static readonly MethodInfo CaptureIntegerWriteSourceMethod =
            typeof(M68040MmuFaultException).GetMethod(nameof(M68040MmuFaultException.CaptureIntegerWriteSource),
                BindingFlags.Instance | BindingFlags.NonPublic)!;

        private static CompiledTrace Compile(
            uint root,
            ReadOnlySpan<M68kDecodedInstruction> instructions,
            bool emitBoundaryCalls,
            bool guardM68000Alignment,
            bool pinM68000Registers,
            bool reportM68040TransferFaults)
        {
            var method = new DynamicMethod(
                (emitBoundaryCalls ? "M68kTrace_" : "M68kPureTrace_") + root.ToString("X6"),
                typeof(int),
                new[] { typeof(M68kJitCore), typeof(int), typeof(long), typeof(IM68kInstructionBoundary) },
                typeof(M68kJitCore).Module,
                skipVisibility: true);
            var il = method.GetILGenerator();
            var returnLabels = new Label[instructions.Length + 1];
            var completedInstructionExitLabels = new Label[instructions.Length];
            for (var i = 0; i < returnLabels.Length; i++)
            {
                returnLabels[i] = il.DefineLabel();
                if (i < completedInstructionExitLabels.Length)
                {
                    completedInstructionExitLabels[i] = il.DefineLabel();
                }
            }

            var canEnter = GetInstanceMethod(emitBoundaryCalls
                ? nameof(CanEnterCompiledInstruction)
                : nameof(CanEnterPureCompiledInstruction));
            var begin = GetInstanceMethod(nameof(BeginCompiledInstruction));
            var finish = GetInstanceMethod(emitBoundaryCalls
                ? nameof(FinishCompiledInstruction)
                : nameof(FinishPureCompiledInstruction));
            GetV2RegisterMasks(
                instructions,
                out var loadDataRegisters,
                out var loadAddressRegisters,
                out var dirtyDataRegisters,
                out var dirtyAddressRegisters);
            var emitContext = M68kOperationEmitter.EmitTraceLocals(
                il,
                pinM68000Registers ? loadDataRegisters : 0,
                pinM68000Registers ? loadAddressRegisters : 0,
                pinM68000Registers ? dirtyDataRegisters : 0,
                pinM68000Registers ? dirtyAddressRegisters : 0,
                deferOperandReadAddressUpdates: reportM68040TransferFaults);

            for (var i = 0; i < instructions.Length; i++)
            {
                var instruction = instructions[i];
                if (guardM68000Alignment)
                {
                    M68kOperationEmitter.EmitM68000AlignmentGuard(il, instruction, emitContext, returnLabels[i]);
                }
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Ldarg_2);
                if (emitBoundaryCalls)
                {
                    il.Emit(OpCodes.Ldarg_3);
                }

                il.Emit(OpCodes.Call, canEnter);
                il.Emit(OpCodes.Brfalse, returnLabels[i]);

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4, unchecked((int)instruction.ProgramCounter));
                il.Emit(OpCodes.Ldc_I4, instruction.Opcode);
                il.Emit(OpCodes.Ldc_I4, unchecked((int)Normalize(instruction.ProgramCounter + (uint)instruction.Length)));
                il.Emit(OpCodes.Ldc_I4, (int)GetClassicM68000Microsequence(in instruction).Kind);
                il.Emit(OpCodes.Ldc_I4, instruction.ExtensionCount);
                il.Emit(OpCodes.Ldc_I4, instruction.Extension0);
                il.Emit(emitBoundaryCalls && i == 0 ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Call, begin);
                il.Emit(OpCodes.Brfalse, returnLabels[i]);

                if (reportM68040TransferFaults &&
                    (instruction.Source.IsMemory || instruction.Destination.IsMemory || instruction.Operation == M68kJitOperation.Bsr))
                {
                    var success = il.DeclareLocal(typeof(bool));
                    il.BeginExceptionBlock();
                    _ = M68kOperationEmitter.Emit(il, instruction, emitContext, completedInstructionExitLabels[i]);
                    il.Emit(OpCodes.Stloc, success);
                    il.BeginCatchBlock(typeof(M68040MmuFaultException));
                    if (instruction.Size == M68kOperandSize.Long && instruction.Destination.IsMemory &&
                        instruction.Operation is M68kJitOperation.Addi or M68kJitOperation.Subi)
                    {
                        il.Emit(OpCodes.Dup);
                        EmitLoadUIntConstant(il, instruction.Source.Immediate);
                        il.Emit(OpCodes.Call, CaptureIntegerWriteSourceMethod);
                    }
                    il.Emit(OpCodes.Ldc_I4, i);
                    il.Emit(OpCodes.Call, SetCompiledInstructionsBeforeFaultMethod);
                    il.Emit(OpCodes.Rethrow);
                    il.EndExceptionBlock();
                    il.Emit(OpCodes.Ldloc, success);
                }
                else
                {
                    _ = M68kOperationEmitter.Emit(il, instruction, emitContext, completedInstructionExitLabels[i]);
                }
                // A declined MOVE16 bulk copy has already executed one
                // interpreter instruction, including any delivered exception.
                il.Emit(OpCodes.Brfalse, instruction.Operation == M68kJitOperation.M68040Move16
                    ? completedInstructionExitLabels[i] : returnLabels[i]);

                il.Emit(OpCodes.Ldarg_0);
                if (emitBoundaryCalls)
                {
                    il.Emit(OpCodes.Ldarg_3);
                }
                il.Emit(OpCodes.Call, finish);
            }

            M68kOperationEmitter.EmitPinnedRegisterWriteback(il, emitContext);
            il.Emit(OpCodes.Ldc_I4, instructions.Length);
            il.Emit(OpCodes.Ret);

            for (var i = 0; i < returnLabels.Length; i++)
            {
                il.MarkLabel(returnLabels[i]);
                M68kOperationEmitter.EmitPinnedRegisterWriteback(il, emitContext);
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Ret);
            }

            for (var i = 0; i < instructions.Length; i++)
            {
                il.MarkLabel(completedInstructionExitLabels[i]);
                il.Emit(OpCodes.Ldarg_0);
                if (emitBoundaryCalls)
                {
                    il.Emit(OpCodes.Ldarg_3);
                }

                il.Emit(OpCodes.Call, finish);
                M68kOperationEmitter.EmitPinnedRegisterWriteback(il, emitContext);
                il.Emit(OpCodes.Ldc_I4, i + 1);
                il.Emit(OpCodes.Ret);
            }

            return (CompiledTrace)method.CreateDelegate(typeof(CompiledTrace));
        }

        private bool TryCompileV2Trace(uint root, V2TraceTier tier, out V2TraceCompilation trace)
        {
            trace = default;
            if (!TryCreateV2TracePlan(root, tier, out var plan))
            {
                return false;
            }

            trace = CompileV2FromPlan(
                root,
                plan,
                _v2BusGraphEnabled,
                _cpuModel == M68kJitCpuModel.M68000,
                _cpuModel == M68kJitCpuModel.M68040 && State.M68040Mmu.Enabled,
                _cpuModel == M68kJitCpuModel.M68040 && _directRamBus != null && _directRamMap.IsValid,
                _uncachedFastRamTraces,
                _minimalCycleTiming);
            RecordV2CompiledTrace(tier);
            return true;
        }

        private bool TryCreateV2TracePlan(uint root, V2TraceTier tier, out V2TracePlan trace)
        {
            trace = default;
            if (!_v2Enabled)
            {
                RecordV2Rejection(V2TraceRejectionReason.Disabled);
                return false;
            }

            if (_v2DisabledRoots.Contains(root))
            {
                RecordV2Rejection(V2TraceRejectionReason.Disabled);
                return false;
            }

            if (_amigaBus == null)
            {
                RecordV2Rejection(V2TraceRejectionReason.NoBus);
                return false;
            }

            if (!IsJitEligibleInstructionAddress(root))
            {
                RecordV2Rejection(V2TraceRejectionReason.ChipRam);
                return false;
            }

            if (!TryCollectV2Instructions(
                root,
                tier,
                out var instructions,
                out var codeStart,
                out var byteLength,
                out var hasInternalLoop,
                out var pureCpuBatchEligible,
                out var fastReadOnlyBatchEligible,
                out var externalHandoffTargets,
                out var rejectionReason,
                out var rejectedInstruction))
            {
                RecordV2Rejection(rejectionReason, rejectedInstruction);
                return false;
            }

            trace = new V2TracePlan(
                tier,
                instructions,
                codeStart,
                byteLength,
                hasInternalLoop,
                pureCpuBatchEligible,
                fastReadOnlyBatchEligible,
                externalHandoffTargets);
            return true;
        }

        private static V2TraceCompilation CompileV2FromPlan(
            uint root,
            V2TracePlan plan,
            bool useGraph,
            bool useM68000MemoryHelpers,
            bool m68040TranslationChecksEnabled,
            bool m68040DirectRamEnabled,
            bool guardCodeWrites,
            bool minimalCycleTiming,
            bool fastRamFusion = false)
        {
            var compiled = CompileV2(
                root,
                plan.Tier,
                plan.Instructions,
                plan.CodeStart,
                plan.ByteLength,
                plan.PureCpuBatchEligible,
                plan.FastReadOnlyBatchEligible,
                useGraph,
                useM68000MemoryHelpers,
                m68040TranslationChecksEnabled,
                m68040DirectRamEnabled,
                guardCodeWrites,
                minimalCycleTiming,
                fastRamFusion);
            return new V2TraceCompilation(
                compiled,
                plan.Tier,
                plan.Instructions,
                plan.CodeStart,
                plan.ByteLength,
                plan.HasInternalLoop,
                plan.PureCpuBatchEligible);
        }

        private bool TryCollectV2Instructions(
            uint root,
            V2TraceTier tier,
            out M68kDecodedInstruction[] instructions,
            out uint codeStart,
            out int byteLength,
            out bool hasInternalLoop,
            out bool pureCpuBatchEligible,
            out bool fastReadOnlyBatchEligible,
            out uint[] externalHandoffTargets,
            out V2TraceRejectionReason rejectionReason,
            out M68kDecodedInstruction rejectedInstruction)
        {
            instructions = Array.Empty<M68kDecodedInstruction>();
            codeStart = root;
            byteLength = 0;
            hasInternalLoop = false;
            pureCpuBatchEligible = true;
            fastReadOnlyBatchEligible = false;
            externalHandoffTargets = Array.Empty<uint>();
            rejectionReason = V2TraceRejectionReason.Empty;
            rejectedInstruction = default;
            if (_amigaBus == null)
            {
                rejectionReason = V2TraceRejectionReason.NoBus;
                return false;
            }

            var (maxInstructions, maxBytes) = GetV2TierLimits(tier);
            var codeReader = CreateTraceCodeReader();
            var collectCalls = _cpuModel == M68kJitCpuModel.M68000
                ? _v2BusAccessEnabled && _v2BusGraphEnabled
                : _uncachedFastRamTraces && tier == V2TraceTier.Tier3;
            var collected = new Dictionary<uint, M68kDecodedInstruction>();
            var queued = new HashSet<uint>();
            List<uint>? externalTargets = null;
            var work = new Queue<uint>();
            var codeEnd = root;
            var hasBranch = false;
            var hasBusAccess = false;
            var hasFastReadOnlyAccess = false;
            var canCollectBusGraph = _v2BusAccessEnabled && _v2BusGraphEnabled;
            EnqueueV2GraphAddress(root, codeStart, codeEnd, maxBytes, work, queued);
            while (work.Count > 0 && collected.Count < maxInstructions)
            {
                var pc = work.Dequeue();
                if (collected.ContainsKey(pc))
                {
                    continue;
                }

                while (collected.Count < maxInstructions)
                {
                    if (collected.ContainsKey(pc))
                    {
                        break;
                    }

                    if (!IsJitEligibleInstructionAddress(pc))
                    {
                        if (collected.Count == 0)
                        {
                            rejectionReason = V2TraceRejectionReason.ChipRam;
                            return false;
                        }

                        break;
                    }

                    if (!M68kDecoder.TryDecode(codeReader, pc, out var instruction, out _, _cpuModel))
                    {
                        if (collected.Count == 0)
                        {
                            rejectionReason = V2TraceRejectionReason.DecodeFailure;
                            return false;
                        }

                        break;
                    }

                    if (!TryExtendV2CodeRange(
                        codeStart,
                        codeEnd,
                        instruction.ProgramCounter,
                        instruction.Length,
                        maxBytes,
                        out var candidateCodeStart,
                        out var candidateCodeEnd))
                    {
                        if (collected.Count == 0)
                        {
                            rejectionReason = V2TraceRejectionReason.Budget;
                            return false;
                        }

                        break;
                    }

                    if (!IsV2Instruction(instruction, out var instructionRejectionReason))
                    {
                        if (collected.Count == 0)
                        {
                            rejectionReason = instructionRejectionReason;
                            rejectedInstruction = instruction;
                            return false;
                        }

                        RecordV2UnsupportedInstruction(instructionRejectionReason, instruction);
                        break;
                    }

                    if (collectCalls && instruction.Operation == M68kJitOperation.Bsr)
                    {
                        collected.Add(pc, instruction);
                        codeStart = candidateCodeStart;
                        codeEnd = candidateCodeEnd;
                        hasBusAccess = true;
                        EnqueueV2GraphAddress(GetBranchTarget(instruction), codeStart, codeEnd, maxBytes, work, queued);
                        EnqueueV2GraphAddress(GetInstructionFallthrough(instruction), codeStart, codeEnd, maxBytes, work, queued);
                        break;
                    }

                    if (IsV2TerminalBusControlInstruction(instruction))
                    {
                        if (hasBranch && !canCollectBusGraph)
                        {
                            break;
                        }

                        collected.Add(pc, instruction);
                        codeStart = candidateCodeStart;
                        codeEnd = candidateCodeEnd;
                        hasBusAccess = true;
                        break;
                    }

                    if (IsV2BranchInstruction(instruction))
                    {
                        if (hasBusAccess && !canCollectBusGraph)
                        {
                            break;
                        }

                        collected.Add(pc, instruction);
                        codeStart = candidateCodeStart;
                        codeEnd = candidateCodeEnd;
                        hasBranch = true;
                        if (instruction.Operation == M68kJitOperation.Jmp)
                        {
                            break;
                        }

                        var target = GetBranchTarget(instruction);
                        if (CanIncludeV2GraphAddress(codeStart, codeEnd, target, maxBytes))
                        {
                            hasInternalLoop |= target <= instruction.ProgramCounter;
                            EnqueueV2GraphAddress(target, codeStart, codeEnd, maxBytes, work, queued);
                        }
                        else
                        {
                            AddV2ExternalHandoffTarget(ref externalTargets, target);
                        }

                        if (instruction.Operation is M68kJitOperation.Bcc or M68kJitOperation.Dbcc or
                            M68kJitOperation.M68040Fbcc or M68kJitOperation.M68040Fdbcc)
                        {
                            var fallthrough = Normalize(instruction.ProgramCounter + (uint)instruction.Length);
                            if (CanIncludeV2GraphAddress(codeStart, codeEnd, fallthrough, maxBytes))
                            {
                                EnqueueV2GraphAddress(fallthrough, codeStart, codeEnd, maxBytes, work, queued);
                            }
                            else
                            {
                                AddV2ExternalHandoffTarget(ref externalTargets, fallthrough);
                            }
                        }

                        break;
                    }

                    var instructionPure = IsV2PureCpuInstruction(instruction);
                    var instructionFastReadOnly = !_v2BusAccessEnabled &&
                        _v2FastReadEnabled &&
                        IsV2FastReadOnlyBatchInstruction(instruction) &&
                        ((!hasFastReadOnlyAccess && collected.Count == 0) ||
                            IsV2StaticallyZeroWaitFastReadInstruction(instruction) ||
                            IsV2PcIndexFastReadOnlyBatchInstruction(instruction));
                    if (instructionFastReadOnly)
                    {
                        hasFastReadOnlyAccess = true;
                    }

                    if (!instructionPure && !instructionFastReadOnly)
                    {
                        if (hasBranch && !canCollectBusGraph)
                        {
                            break;
                        }

                        hasBusAccess = true;
                    }

                    collected.Add(pc, instruction);
                    codeStart = candidateCodeStart;
                    codeEnd = candidateCodeEnd;

                    pc = Normalize(pc + (uint)instruction.Length);
                    if (!CanIncludeV2GraphAddress(codeStart, codeEnd, pc, maxBytes))
                    {
                        break;
                    }
                }
            }

            if (collected.Count == 0)
            {
                rejectionReason = V2TraceRejectionReason.Empty;
                return false;
            }

            instructions = CopyAndSortV2GraphInstructions(root, collected.Values, collected.Count);

            byteLength = GetCodeRangeByteLength(codeStart, codeEnd);
            pureCpuBatchEligible = !hasBusAccess;
            fastReadOnlyBatchEligible = pureCpuBatchEligible && hasFastReadOnlyAccess;
            externalHandoffTargets = externalTargets?.ToArray() ?? Array.Empty<uint>();
            if (hasBusAccess && !_v2BusAccessEnabled)
            {
                rejectionReason = V2TraceRejectionReason.Empty;
                return false;
            }

            return true;
        }

        private void CompleteV2TraceExecution(TraceEntry trace, int executed)
        {
            if (trace.HasFastRamFusionEntries)
            {
                // Only a fused trace that just committed an interior PC can
                // borrow that entry at the next dispatch.
                var pc = State.ProgramCounter;
                if (pc != trace.Root)
                {
                    _fastRamFusionContinuation = trace;
                    _fastRamFusionContinuationPc = pc;
                }
                return;
            }

            if (!_v2Enabled || trace.V2Compiled == null || executed <= 0 || _v2DisabledRoots.Contains(trace.Root))
            {
                return;
            }

            _v2TraceBranchExits.TryGetValue(trace.Root, out var branchExits);
            if (_uncachedFastRamTraces && !trace.V2HasInternalLoop && branchExits == 0)
            {
                // Linked straight-line traces can be promoted after a side exit.
                // Execution count alone only promotes traces with an internal loop.
                return;
            }

            _v2TraceHits.TryGetValue(trace.Root, out var hits);
            hits++;
            _v2TraceHits[trace.Root] = hits;
            var nextTier = GetNextV2PromotionTier(
                trace,
                hits,
                branchExits,
                out var branchPressurePromotion);
            if (nextTier == V2TraceTier.None)
            {
                return;
            }

            if (_asyncJitEnabled)
            {
                if (TryQueueAsyncV2Promotion(
                    trace,
                    nextTier,
                    branchPressurePromotion,
                    CalculateAsyncCompilePriority(
                        trace.Root,
                        nextTier,
                        M68kJitCompileReason.Promotion,
                        hits,
                        branchExits,
                        trace.V2HasInternalLoop)) ||
                    !_asyncJitSyncFallbackEnabled)
                {
                    return;
                }
            }

            if (!TryCompileV2Trace(trace.Root, nextTier, out var promoted))
            {
                return;
            }

            if (!V2PromotionExpandsTrace(trace, promoted) &&
                (!branchPressurePromotion || !CanV2TierPromoteFurther(nextTier)))
            {
                BlockV2PromotionTier(trace.Root, nextTier);
                return;
            }

            var codeStart = trace.CodeStart;
            var codeEnd = Normalize(trace.CodeStart + (uint)trace.ByteLength);
            ExtendCodeRange(ref codeStart, ref codeEnd, promoted.CodeStart, promoted.ByteLength);
            var byteLength = GetCodeRangeByteLength(codeStart, codeEnd);
            var codeWords = codeStart != trace.CodeStart || byteLength != trace.ByteLength
                ? CaptureTraceWords(codeStart, byteLength)
                : trace.CodeWords;
            var startGeneration = _amigaBus?.GetCodePageGeneration(codeStart) ?? trace.StartGeneration;
            var endGeneration = _amigaBus?.GetCodePageGeneration(Normalize(codeStart + (uint)byteLength - 1u)) ??
                trace.EndGeneration;
            var updated = trace.WithV2(
                codeStart,
                byteLength,
                startGeneration,
                endGeneration,
                codeWords,
                promoted.Compiled!,
                promoted.Tier,
                promoted.InstructionCount,
                promoted.HasInternalLoop,
                promoted.PureCpuBatchEligible,
                _cpuModel == M68kJitCpuModel.M68000
                    ? GetM68000V2PipelineMode(promoted.Instructions, promoted.PureCpuBatchEligible, promoted.HasInternalLoop)
                    : M68000V2PipelineMode.Discard);
            AddTrace(updated);
            _v2TraceHits[trace.Root] = hits;
            _v2TraceBranchExits[trace.Root] = 0;
            _v2BlockedPromotionTiers.Remove(trace.Root);
            _counters.V2TierPromotions++;
            if (branchPressurePromotion)
            {
                _counters.V2TierPressurePromotions++;
            }
        }

        private static bool V2PromotionExpandsTrace(TraceEntry trace, V2TraceCompilation promoted)
            => promoted.CodeStart != trace.CodeStart ||
                promoted.ByteLength > trace.ByteLength ||
                promoted.InstructionCount > trace.V2InstructionCount;

        private bool CanV2TierPromoteFurther(V2TraceTier tier)
            => tier switch
            {
                V2TraceTier.Tier0 or V2TraceTier.Tier1 => true,
                V2TraceTier.Tier2 => _v2Tier3Enabled,
                _ => false
            };

        private bool IsV2PromotionTierBlocked(uint root, V2TraceTier tier)
        {
            return _v2BlockedPromotionTiers.TryGetValue(root, out var blocked) &&
                (blocked & (1 << (int)tier)) != 0;
        }

        private void BlockV2PromotionTier(uint root, V2TraceTier tier)
        {
            _v2BlockedPromotionTiers.TryGetValue(root, out var blocked);
            _v2BlockedPromotionTiers[root] = blocked | (1 << (int)tier);
        }

        private V2TraceTier GetNextV2PromotionTier(
            TraceEntry trace,
            int hits,
            int branchExits,
            out bool branchPressurePromotion)
        {
            branchPressurePromotion = false;
            if (TryGetV2PromotionCandidate(trace, hits, branchExits, V2TraceTier.Tier1, out branchPressurePromotion) ||
                TryGetV2PromotionCandidate(trace, hits, branchExits, V2TraceTier.Tier2, out branchPressurePromotion) ||
                TryGetV2PromotionCandidate(trace, hits, branchExits, V2TraceTier.Tier3, out branchPressurePromotion))
            {
                return branchPressurePromotion
                    ? GetHighestEligibleV2PromotionTier(trace, branchExits)
                    : GetHighestEligibleV2HitPromotionTier(trace, hits);
            }

            return V2TraceTier.None;
        }

        private bool TryGetV2PromotionCandidate(
            TraceEntry trace,
            int hits,
            int branchExits,
            V2TraceTier candidateTier,
            out bool branchPressurePromotion)
        {
            branchPressurePromotion = false;
            if (candidateTier <= trace.V2Tier ||
                IsV2PromotionTierBlocked(trace.Root, candidateTier) ||
                (candidateTier == V2TraceTier.Tier3 && !_v2Tier3Enabled))
            {
                return false;
            }

            var hitThreshold = candidateTier switch
            {
                V2TraceTier.Tier1 => V2Tier1PromotionHits,
                V2TraceTier.Tier2 => V2Tier2PromotionHits,
                V2TraceTier.Tier3 => V2Tier3PromotionHits,
                _ => int.MaxValue
            };
            if (trace.V2HasInternalLoop && hits >= hitThreshold)
            {
                return true;
            }

            var branchThreshold = candidateTier switch
            {
                V2TraceTier.Tier1 => V2Tier1BranchExitPromotionExits,
                V2TraceTier.Tier2 => V2Tier2BranchExitPromotionExits,
                V2TraceTier.Tier3 => V2Tier3BranchExitPromotionExits,
                _ => int.MaxValue
            };
            if (branchExits >= branchThreshold)
            {
                branchPressurePromotion = true;
                return true;
            }

            return false;
        }

        private V2TraceTier GetHighestEligibleV2PromotionTier(TraceEntry trace, int branchExits)
        {
            var tier = V2TraceTier.None;
            if (TryGetV2PromotionCandidate(trace, hits: 0, branchExits, V2TraceTier.Tier1, out _))
            {
                tier = V2TraceTier.Tier1;
            }

            if (TryGetV2PromotionCandidate(trace, hits: 0, branchExits, V2TraceTier.Tier2, out _))
            {
                tier = V2TraceTier.Tier2;
            }

            if (TryGetV2PromotionCandidate(trace, hits: 0, branchExits, V2TraceTier.Tier3, out _))
            {
                tier = V2TraceTier.Tier3;
            }

            return tier;
        }

        private V2TraceTier GetHighestEligibleV2HitPromotionTier(TraceEntry trace, int hits)
        {
            var tier = V2TraceTier.None;
            if (TryGetV2PromotionCandidate(trace, hits, branchExits: 0, V2TraceTier.Tier1, out _))
            {
                tier = V2TraceTier.Tier1;
            }

            if (TryGetV2PromotionCandidate(trace, hits, branchExits: 0, V2TraceTier.Tier2, out _))
            {
                tier = V2TraceTier.Tier2;
            }

            if (TryGetV2PromotionCandidate(trace, hits, branchExits: 0, V2TraceTier.Tier3, out _))
            {
                tier = V2TraceTier.Tier3;
            }

            return tier;
        }

        private static (int Instructions, int Bytes) GetV2TierLimits(V2TraceTier tier)
            => tier switch
            {
                V2TraceTier.Tier3 => (V2Tier3TraceInstructions, V2Tier3TraceBytes),
                V2TraceTier.Tier2 => (V2Tier2TraceInstructions, V2Tier2TraceBytes),
                V2TraceTier.Tier1 => (V2Tier1TraceInstructions, V2Tier1TraceBytes),
                _ => (V2Tier0TraceInstructions, V2Tier0TraceBytes)
            };

        private static V2TraceTier GetWorkerGraphExpansionTier(
            V2TraceTier tier,
            M68kTraceCompilationOptions options)
        {
            if (!options.WorkerGraphExpansionEnabled)
            {
                return tier;
            }

            return tier switch
            {
                V2TraceTier.Tier0 => V2TraceTier.Tier1,
                V2TraceTier.Tier1 => V2TraceTier.Tier2,
                V2TraceTier.Tier2 when options.V2Tier3Enabled => V2TraceTier.Tier3,
                _ => tier
            };
        }

        private static int GetCodeRangeByteLength(uint codeStart, uint codeEnd)
            => (int)Normalize(codeEnd - codeStart);

        private static void ExtendCodeRange(ref uint codeStart, ref uint codeEnd, uint address, int byteLength)
        {
            var candidateStart = Normalize(address);
            var candidateEnd = Normalize(candidateStart + (uint)byteLength);
            if (candidateStart < codeStart)
            {
                codeStart = candidateStart;
            }

            if (candidateEnd > codeEnd)
            {
                codeEnd = candidateEnd;
            }
        }

        private static bool TryExtendV2CodeRange(
            uint codeStart,
            uint codeEnd,
            uint address,
            int byteLength,
            int maxBytes,
            out uint newCodeStart,
            out uint newCodeEnd)
        {
            newCodeStart = codeStart;
            newCodeEnd = codeEnd;
            ExtendCodeRange(ref newCodeStart, ref newCodeEnd, address, byteLength);
            return GetCodeRangeByteLength(newCodeStart, newCodeEnd) <= maxBytes;
        }

        private static void EnqueueV2GraphAddress(
            uint address,
            uint codeStart,
            uint codeEnd,
            int maxBytes,
            Queue<uint> work,
            HashSet<uint> queued)
        {
            if (!CanIncludeV2GraphAddress(codeStart, codeEnd, address, maxBytes) || !queued.Add(address))
            {
                return;
            }

            work.Enqueue(address);
        }

        private static void AddV2ExternalHandoffTarget(ref List<uint>? targets, uint target)
        {
            target = Normalize(target);
            targets ??= new List<uint>();
            if (!targets.Contains(target))
            {
                targets.Add(target);
            }
        }

        private static bool CanIncludeV2GraphAddress(uint codeStart, uint codeEnd, uint address, int maxBytes)
            => TryExtendV2CodeRange(codeStart, codeEnd, address, 2, maxBytes, out _, out _);

        private static M68kDecodedInstruction[] CopyAndSortV2GraphInstructions(
            uint root,
            IEnumerable<M68kDecodedInstruction> instructions,
            int count)
        {
            var sorted = new M68kDecodedInstruction[count];
            var index = 0;
            foreach (var instruction in instructions)
            {
                sorted[index++] = instruction;
            }

            Array.Sort(
                sorted,
                (left, right) => Normalize(left.ProgramCounter - root).CompareTo(Normalize(right.ProgramCounter - root)));
            return sorted;
        }

        private bool IsV2Instruction(M68kDecodedInstruction instruction, out V2TraceRejectionReason rejectionReason)
        {
            rejectionReason = V2TraceRejectionReason.None;
            var allowMemoryRead = _v2MemoryReadEnabled || _v2FastReadEnabled || _v2BusAccessEnabled;
            var supported = instruction.Operation switch
            {
                M68kJitOperation.Nop => true,
                M68kJitOperation.Moveq => true,
                M68kJitOperation.Move => IsV2MoveInstruction(instruction),
                M68kJitOperation.Movea => IsV2ReadableSource(instruction.Source, allowMemoryRead) &&
                    instruction.Destination.Kind == M68kJitEaKind.AddressRegister,
                M68kJitOperation.Lea => IsV2AddressOnlyEa(instruction.Source),
                M68kJitOperation.Addq or M68kJitOperation.Subq => instruction.Destination.Kind is
                    M68kJitEaKind.DataRegister or M68kJitEaKind.AddressRegister ||
                    (_v2BusAccessEnabled && IsV2MemoryWriteEa(instruction.Destination)),
                M68kJitOperation.Clr => instruction.Destination.Kind == M68kJitEaKind.DataRegister ||
                    (_v2BusAccessEnabled && IsV2MemoryWriteEa(instruction.Destination)),
                M68kJitOperation.Tst => instruction.Destination.Kind == M68kJitEaKind.DataRegister ||
                    (allowMemoryRead && IsV2MemoryReadEa(instruction.Destination)),
                M68kJitOperation.Addi or M68kJitOperation.Subi => instruction.Destination.Kind == M68kJitEaKind.DataRegister,
                M68kJitOperation.Andi or M68kJitOperation.Ori or M68kJitOperation.Eori => instruction.Destination.Kind == M68kJitEaKind.DataRegister ||
                    (_v2BusAccessEnabled && IsV2MemoryWriteEa(instruction.Destination)),
                M68kJitOperation.Cmpi => instruction.Destination.Kind == M68kJitEaKind.DataRegister ||
                    (allowMemoryRead && IsV2MemoryReadEa(instruction.Destination)),
                M68kJitOperation.Add or M68kJitOperation.Sub => IsV2AddSubInstruction(instruction),
                M68kJitOperation.Cmp => IsV2ReadableSource(instruction.Source, allowMemoryRead),
                M68kJitOperation.Cmpa => IsV2ReadableSource(instruction.Source, allowMemoryRead),
                M68kJitOperation.Cmpm => IsV2CmpmInstruction(instruction, _v2BusAccessEnabled),
                M68kJitOperation.Abcd or M68kJitOperation.Sbcd or M68kJitOperation.Nbcd => IsV2RegisterBcdInstruction(instruction),
                M68kJitOperation.And or M68kJitOperation.Or => IsV2LogicalInstruction(instruction, allowMemoryRead),
                M68kJitOperation.Eor => instruction.Destination.Kind == M68kJitEaKind.DataRegister ||
                    (_v2BusAccessEnabled && IsV2MemoryWriteEa(instruction.Destination)),
                M68kJitOperation.Not or M68kJitOperation.Neg or M68kJitOperation.Negx => instruction.Destination.Kind == M68kJitEaKind.DataRegister,
                M68kJitOperation.ExtWord or M68kJitOperation.ExtLong or M68kJitOperation.Swap or M68kJitOperation.Exg => true,
                M68kJitOperation.ShiftRegister => true,
                M68kJitOperation.BitImmediate or M68kJitOperation.BitDynamic => IsV2BitInstruction(instruction),
                M68kJitOperation.OriToCcr or
                M68kJitOperation.OriToSr or
                M68kJitOperation.AndiToCcr or
                M68kJitOperation.AndiToSr or
                M68kJitOperation.EoriToCcr or
                M68kJitOperation.EoriToSr => true,
                M68kJitOperation.MoveToCcr or
                M68kJitOperation.MoveToSr => IsV2ReadableSource(instruction.Source, allowMemoryRead),
                M68kJitOperation.Pea => IsV2AddressOnlyEa(instruction.Source),
                M68kJitOperation.Movem => true,
                M68kJitOperation.Mulu or M68kJitOperation.Muls => IsV2MultiplyInstruction(instruction),
                M68kJitOperation.Divu or M68kJitOperation.Divs => IsV2DivideInstruction(instruction),
                M68kJitOperation.Jmp or M68kJitOperation.Jsr => IsV2AddressOnlyEa(instruction.Source),
                M68kJitOperation.Bsr or M68kJitOperation.Rts => true,
                M68kJitOperation.Bra or M68kJitOperation.Bcc or M68kJitOperation.Dbcc => true,
                M68kJitOperation.M68040Move16 => _cpuModel == M68kJitCpuModel.M68040 && _v2BusAccessEnabled,
                M68kJitOperation.M68040Fpu => !M68040FpuHelpers.UsesBus(instruction) || _v2BusAccessEnabled,
                M68kJitOperation.M68040Fbcc or M68kJitOperation.M68040Fdbcc or
                M68kJitOperation.M68040Fscc or M68kJitOperation.M68040Ftrapcc => _cpuModel == M68kJitCpuModel.M68040,
                _ => false
            };
            if (supported)
            {
                return true;
            }

            rejectionReason = instruction.Operation switch
            {
                M68kJitOperation.Move or
                M68kJitOperation.Movea or
                M68kJitOperation.Lea or
                M68kJitOperation.Add or
                M68kJitOperation.Addi or
                M68kJitOperation.Addq or
                M68kJitOperation.Sub or
                M68kJitOperation.Subi or
                M68kJitOperation.Subq or
                M68kJitOperation.Tst or
                M68kJitOperation.Cmpi or
                M68kJitOperation.Cmp or
                M68kJitOperation.Cmpa or
                M68kJitOperation.And or
                M68kJitOperation.Andi or
                M68kJitOperation.Or or
                M68kJitOperation.Ori or
                M68kJitOperation.Eor or
                M68kJitOperation.Eori or
                M68kJitOperation.Not or
                M68kJitOperation.Neg or
                M68kJitOperation.Negx or
                M68kJitOperation.Mulu or
                M68kJitOperation.Muls or
                M68kJitOperation.Divu or
                M68kJitOperation.Divs or
                M68kJitOperation.Jmp or
                M68kJitOperation.Jsr => V2TraceRejectionReason.UnsupportedEa,
                _ => V2TraceRejectionReason.UnsupportedOperation
            };
            return false;
        }

        private static bool IsV2Instruction(
            M68kDecodedInstruction instruction,
            M68kTraceCompilationOptions options,
            out V2TraceRejectionReason rejectionReason)
        {
            rejectionReason = V2TraceRejectionReason.None;
            var allowMemoryRead = options.V2MemoryReadEnabled || options.V2FastReadEnabled || options.V2BusAccessEnabled;
            var supported = instruction.Operation switch
            {
                M68kJitOperation.Nop => true,
                M68kJitOperation.Moveq => true,
                M68kJitOperation.Move => IsV2MoveInstruction(instruction, options, allowMemoryRead),
                M68kJitOperation.Movea => IsV2ReadableSource(instruction.Source, allowMemoryRead) &&
                    instruction.Destination.Kind == M68kJitEaKind.AddressRegister,
                M68kJitOperation.Lea => IsV2AddressOnlyEa(instruction.Source),
                M68kJitOperation.Addq or M68kJitOperation.Subq => instruction.Destination.Kind is
                    M68kJitEaKind.DataRegister or M68kJitEaKind.AddressRegister ||
                    (options.V2BusAccessEnabled && IsV2MemoryWriteEa(instruction.Destination)),
                M68kJitOperation.Clr => instruction.Destination.Kind == M68kJitEaKind.DataRegister ||
                    (options.V2BusAccessEnabled && IsV2MemoryWriteEa(instruction.Destination)),
                M68kJitOperation.Tst => instruction.Destination.Kind == M68kJitEaKind.DataRegister ||
                    (allowMemoryRead && IsV2MemoryReadEa(instruction.Destination)),
                M68kJitOperation.Addi or M68kJitOperation.Subi => instruction.Destination.Kind == M68kJitEaKind.DataRegister,
                M68kJitOperation.Andi or M68kJitOperation.Ori or M68kJitOperation.Eori => instruction.Destination.Kind == M68kJitEaKind.DataRegister ||
                    (options.V2BusAccessEnabled && IsV2MemoryWriteEa(instruction.Destination)),
                M68kJitOperation.Cmpi => instruction.Destination.Kind == M68kJitEaKind.DataRegister ||
                    (allowMemoryRead && IsV2MemoryReadEa(instruction.Destination)),
                M68kJitOperation.Add or M68kJitOperation.Sub => IsV2AddSubInstruction(instruction, options, allowMemoryRead),
                M68kJitOperation.Cmp => IsV2ReadableSource(instruction.Source, allowMemoryRead),
                M68kJitOperation.Cmpa => IsV2ReadableSource(instruction.Source, allowMemoryRead),
                M68kJitOperation.Cmpm => IsV2CmpmInstruction(instruction, options.V2BusAccessEnabled),
                M68kJitOperation.Abcd or M68kJitOperation.Sbcd or M68kJitOperation.Nbcd => IsV2RegisterBcdInstruction(instruction),
                M68kJitOperation.And or M68kJitOperation.Or => IsV2LogicalInstruction(instruction, options, allowMemoryRead),
                M68kJitOperation.Eor => instruction.Destination.Kind == M68kJitEaKind.DataRegister ||
                    (options.V2BusAccessEnabled && IsV2MemoryWriteEa(instruction.Destination)),
                M68kJitOperation.Not or M68kJitOperation.Neg or M68kJitOperation.Negx => instruction.Destination.Kind == M68kJitEaKind.DataRegister,
                M68kJitOperation.ExtWord or M68kJitOperation.ExtLong or M68kJitOperation.Swap or M68kJitOperation.Exg => true,
                M68kJitOperation.ShiftRegister => true,
                M68kJitOperation.BitImmediate or M68kJitOperation.BitDynamic => IsV2BitInstruction(instruction, options),
                M68kJitOperation.OriToCcr or
                M68kJitOperation.OriToSr or
                M68kJitOperation.AndiToCcr or
                M68kJitOperation.AndiToSr or
                M68kJitOperation.EoriToCcr or
                M68kJitOperation.EoriToSr => true,
                M68kJitOperation.MoveToCcr or
                M68kJitOperation.MoveToSr => IsV2ReadableSource(instruction.Source, allowMemoryRead),
                M68kJitOperation.Pea => IsV2AddressOnlyEa(instruction.Source),
                M68kJitOperation.Movem => true,
                M68kJitOperation.Mulu or M68kJitOperation.Muls => IsV2MultiplyInstruction(instruction, options),
                M68kJitOperation.Divu or M68kJitOperation.Divs => IsV2DivideInstruction(instruction, options),
                M68kJitOperation.Jmp or M68kJitOperation.Jsr => IsV2AddressOnlyEa(instruction.Source),
                M68kJitOperation.Bsr or M68kJitOperation.Rts => true,
                M68kJitOperation.Bra or M68kJitOperation.Bcc or M68kJitOperation.Dbcc => true,
                M68kJitOperation.M68040Move16 => options.CpuModel == M68kJitCpuModel.M68040 && options.V2BusAccessEnabled,
                M68kJitOperation.M68040Fpu => !M68040FpuHelpers.UsesBus(instruction) || options.V2BusAccessEnabled,
                M68kJitOperation.M68040Fbcc or M68kJitOperation.M68040Fdbcc or
                M68kJitOperation.M68040Fscc or M68kJitOperation.M68040Ftrapcc => options.CpuModel == M68kJitCpuModel.M68040,
                _ => false
            };
            if (supported)
            {
                return true;
            }

            rejectionReason = instruction.Operation switch
            {
                M68kJitOperation.Move or
                M68kJitOperation.Movea or
                M68kJitOperation.Lea or
                M68kJitOperation.Add or
                M68kJitOperation.Addi or
                M68kJitOperation.Addq or
                M68kJitOperation.Sub or
                M68kJitOperation.Subi or
                M68kJitOperation.Subq or
                M68kJitOperation.Tst or
                M68kJitOperation.Cmpi or
                M68kJitOperation.Cmp or
                M68kJitOperation.Cmpa or
                M68kJitOperation.And or
                M68kJitOperation.Andi or
                M68kJitOperation.Or or
                M68kJitOperation.Ori or
                M68kJitOperation.Eor or
                M68kJitOperation.Eori or
                M68kJitOperation.Not or
                M68kJitOperation.Neg or
                M68kJitOperation.Negx or
                M68kJitOperation.Mulu or
                M68kJitOperation.Muls or
                M68kJitOperation.Divu or
                M68kJitOperation.Divs or
                M68kJitOperation.Jmp or
                M68kJitOperation.Jsr => V2TraceRejectionReason.UnsupportedEa,
                _ => V2TraceRejectionReason.UnsupportedOperation
            };
            return false;
        }

        private static bool IsV2MoveInstruction(
            M68kDecodedInstruction instruction,
            M68kTraceCompilationOptions options,
            bool allowMemoryRead)
        {
            if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
            {
                return IsV2ReadableSource(instruction.Source, allowMemoryRead);
            }

            return options.V2BusAccessEnabled &&
                IsV2ReadableSource(instruction.Source, allowMemoryRead) &&
                IsV2MemoryWriteEa(instruction.Destination);
        }

        private static bool IsV2LogicalInstruction(
            M68kDecodedInstruction instruction,
            M68kTraceCompilationOptions options,
            bool allowMemoryRead)
        {
            if (instruction.Variant == 1)
            {
                return options.V2BusAccessEnabled && IsV2MemoryWriteEa(instruction.Destination);
            }

            return instruction.Variant == 0 &&
                instruction.Source.Kind != M68kJitEaKind.AddressRegister &&
                IsV2ReadableSource(instruction.Source, allowMemoryRead);
        }

        private static bool IsV2AddSubInstruction(
            M68kDecodedInstruction instruction,
            M68kTraceCompilationOptions options,
            bool allowMemoryRead)
        {
            if (instruction.Variant == 2)
            {
                return IsV2ReadableSource(instruction.Source, allowMemoryRead);
            }

            if (instruction.Variant == 1)
            {
                return options.V2BusAccessEnabled && IsV2MemoryWriteEa(instruction.Destination);
            }

            return instruction.Variant == 0 &&
                instruction.Register >= 0 &&
                IsV2ReadableSource(instruction.Source, allowMemoryRead);
        }

        private static bool IsV2MultiplyInstruction(M68kDecodedInstruction instruction, M68kTraceCompilationOptions options)
            => instruction.Source.Kind is M68kJitEaKind.DataRegister or M68kJitEaKind.Immediate ||
                (options.V2BusAccessEnabled && IsV2MemoryReadEa(instruction.Source));

        private static bool IsV2DivideInstruction(M68kDecodedInstruction instruction, M68kTraceCompilationOptions options)
            => instruction.Source.Kind is M68kJitEaKind.DataRegister or M68kJitEaKind.Immediate ||
                (options.V2BusAccessEnabled && IsV2MemoryReadEa(instruction.Source));

        private static bool IsV2BitInstruction(M68kDecodedInstruction instruction, M68kTraceCompilationOptions options)
        {
            if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
            {
                return true;
            }

            if (!options.V2BusAccessEnabled && !options.V2MemoryReadEnabled && (!options.V2FastReadEnabled || instruction.Variant != 0))
            {
                return false;
            }

            return instruction.Variant == 0
                ? IsV2MemoryReadEa(instruction.Destination)
                : IsV2MemoryWriteEa(instruction.Destination);
        }

        private static bool IsV2RegisterOrImmediateSource(M68kDecodedEa ea)
            => ea.Kind is M68kJitEaKind.DataRegister or M68kJitEaKind.AddressRegister or M68kJitEaKind.Immediate;

        private static bool IsV2ReadableSource(M68kDecodedEa ea, bool allowMemoryRead)
            => IsV2RegisterOrImmediateSource(ea) || (allowMemoryRead && IsV2MemoryReadEa(ea));

        private static bool IsV2CmpmInstruction(M68kDecodedInstruction instruction, bool busAccessEnabled)
            => busAccessEnabled &&
                instruction.Size == M68kOperandSize.Byte &&
                instruction.Source.Kind == M68kJitEaKind.AddressPostincrement &&
                instruction.Destination.Kind == M68kJitEaKind.AddressPostincrement;

        private static bool IsV2RegisterBcdInstruction(M68kDecodedInstruction instruction)
            => instruction.Operation == M68kJitOperation.Nbcd
                ? instruction.Destination.Kind == M68kJitEaKind.DataRegister
                : instruction.Source.Kind == M68kJitEaKind.DataRegister &&
                    instruction.Destination.Kind == M68kJitEaKind.DataRegister;

        private static bool IsV2MemoryReadEa(M68kDecodedEa ea)
            => ea.Kind is M68kJitEaKind.AddressIndirect or
                M68kJitEaKind.AddressPostincrement or
                M68kJitEaKind.AddressPredecrement or
                M68kJitEaKind.AddressDisplacement or
                M68kJitEaKind.AddressIndex or
                M68kJitEaKind.AbsoluteWord or
                M68kJitEaKind.AbsoluteLong or
                M68kJitEaKind.PcDisplacement or
                M68kJitEaKind.PcIndex;

        private static bool IsV2MemoryWriteEa(M68kDecodedEa ea)
            => ea.Kind is M68kJitEaKind.AddressIndirect or
                M68kJitEaKind.AddressPostincrement or
                M68kJitEaKind.AddressPredecrement or
                M68kJitEaKind.AddressDisplacement or
                M68kJitEaKind.AddressIndex or
                M68kJitEaKind.AbsoluteWord or
                M68kJitEaKind.AbsoluteLong;

        private bool IsV2MoveInstruction(M68kDecodedInstruction instruction)
        {
            var allowMemoryRead = _v2MemoryReadEnabled || _v2FastReadEnabled || _v2BusAccessEnabled;
            if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
            {
                return IsV2ReadableSource(instruction.Source, allowMemoryRead);
            }

            return _v2BusAccessEnabled &&
                IsV2ReadableSource(instruction.Source, allowMemoryRead) &&
                IsV2MemoryWriteEa(instruction.Destination);
        }

        private bool IsV2LogicalInstruction(M68kDecodedInstruction instruction, bool allowMemoryRead)
        {
            if (instruction.Variant == 1)
            {
                return _v2BusAccessEnabled && IsV2MemoryWriteEa(instruction.Destination);
            }

            return instruction.Variant == 0 &&
                instruction.Source.Kind != M68kJitEaKind.AddressRegister &&
                IsV2ReadableSource(instruction.Source, allowMemoryRead);
        }

        private static bool IsV2PureCpuInstruction(M68kDecodedInstruction instruction)
        {
            return instruction.Operation switch
            {
                M68kJitOperation.Move => !IsV2MemoryReadEa(instruction.Source) &&
                    !IsV2MemoryWriteEa(instruction.Destination),
                M68kJitOperation.Movea => !IsV2MemoryReadEa(instruction.Source),
                M68kJitOperation.Add or
                M68kJitOperation.Sub => !IsV2MemoryReadEa(instruction.Source) &&
                    !IsV2MemoryWriteEa(instruction.Destination),
                M68kJitOperation.Addq or
                M68kJitOperation.Subq => !IsV2MemoryReadEa(instruction.Destination) &&
                    !IsV2MemoryWriteEa(instruction.Destination),
                M68kJitOperation.Cmp => !IsV2MemoryReadEa(instruction.Source) &&
                    !IsV2MemoryWriteEa(instruction.Destination),
                M68kJitOperation.Cmpi => !IsV2MemoryReadEa(instruction.Destination) &&
                    !IsV2MemoryWriteEa(instruction.Destination),
                M68kJitOperation.Cmpa => !IsV2MemoryReadEa(instruction.Source),
                M68kJitOperation.Cmpm => false,
                M68kJitOperation.Abcd or M68kJitOperation.Sbcd or M68kJitOperation.Nbcd => IsV2RegisterBcdInstruction(instruction),
                M68kJitOperation.And or
                M68kJitOperation.Or => !IsV2MemoryReadEa(instruction.Source) &&
                    !IsV2MemoryWriteEa(instruction.Destination),
                M68kJitOperation.Eor or
                M68kJitOperation.Andi or
                M68kJitOperation.Ori or
                M68kJitOperation.Eori => !IsV2MemoryReadEa(instruction.Destination) &&
                    !IsV2MemoryWriteEa(instruction.Destination),
                M68kJitOperation.Clr or
                M68kJitOperation.Tst or
                M68kJitOperation.BitImmediate or
                M68kJitOperation.BitDynamic => !IsV2MemoryReadEa(instruction.Destination) &&
                    !IsV2MemoryWriteEa(instruction.Destination),
                M68kJitOperation.Mulu or
                M68kJitOperation.Muls or
                M68kJitOperation.Divu or
                M68kJitOperation.Divs => !IsV2MemoryReadEa(instruction.Source),
                M68kJitOperation.Movem => false,
                M68kJitOperation.M68040Move16 => false,
                M68kJitOperation.MoveToCcr or
                M68kJitOperation.MoveToSr => !IsV2MemoryReadEa(instruction.Source),
                M68kJitOperation.M68040Fpu => !M68040FpuHelpers.UsesBus(instruction),
                M68kJitOperation.Pea or M68kJitOperation.Jsr or M68kJitOperation.Bsr or M68kJitOperation.Rts => false,
                _ => true
            };
        }

        private bool IsV2AddSubInstruction(M68kDecodedInstruction instruction)
        {
            if (instruction.Variant == 2)
            {
                return IsV2ReadableSource(instruction.Source, _v2MemoryReadEnabled || _v2FastReadEnabled || _v2BusAccessEnabled);
            }

            if (instruction.Variant == 1)
            {
                return _v2BusAccessEnabled && IsV2MemoryWriteEa(instruction.Destination);
            }

            return instruction.Variant == 0 &&
                instruction.Register >= 0 &&
                IsV2ReadableSource(instruction.Source, _v2MemoryReadEnabled || _v2FastReadEnabled || _v2BusAccessEnabled);
        }

        private bool IsV2MultiplyInstruction(M68kDecodedInstruction instruction)
            => instruction.Source.Kind is M68kJitEaKind.DataRegister or M68kJitEaKind.Immediate ||
                (_v2BusAccessEnabled && IsV2MemoryReadEa(instruction.Source));

        private bool IsV2DivideInstruction(M68kDecodedInstruction instruction)
            => instruction.Source.Kind is M68kJitEaKind.DataRegister or M68kJitEaKind.Immediate ||
                (_v2BusAccessEnabled && IsV2MemoryReadEa(instruction.Source));

        private bool IsV2BitInstruction(M68kDecodedInstruction instruction)
        {
            if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
            {
                return true;
            }

            if (!_v2BusAccessEnabled && !_v2MemoryReadEnabled && (!_v2FastReadEnabled || instruction.Variant != 0))
            {
                return false;
            }

            return instruction.Variant == 0
                ? IsV2MemoryReadEa(instruction.Destination)
                : IsV2MemoryWriteEa(instruction.Destination);
        }

        private static bool IsV2FastReadOnlyBatchInstruction(M68kDecodedInstruction instruction)
            => TryGetV2FastReadOnlyMemoryEa(instruction, out _);

        private static bool IsV2PcIndexFastReadOnlyBatchInstruction(M68kDecodedInstruction instruction)
            => TryGetV2FastReadOnlyMemoryEa(instruction, out var ea) &&
                ea.Kind == M68kJitEaKind.PcIndex;

        private bool IsV2StaticallyZeroWaitFastReadInstruction(M68kDecodedInstruction instruction)
        {
            if (_amigaBus == null ||
                !TryGetV2FastReadOnlyMemoryEa(instruction, out var ea) ||
                !TryGetV2StaticMemoryReadAddress(ea, out var address))
            {
                return false;
            }

            return _amigaBus.TryReadJitZeroWaitMemory(address, instruction.Size, out _);
        }

        private static bool TryGetV2FastReadOnlyMemoryEa(M68kDecodedInstruction instruction, out M68kDecodedEa ea)
        {
            ea = instruction.Operation switch
            {
                M68kJitOperation.Move when instruction.Destination.Kind == M68kJitEaKind.DataRegister => instruction.Source,
                M68kJitOperation.Movea when instruction.Destination.Kind == M68kJitEaKind.AddressRegister => instruction.Source,
                M68kJitOperation.Tst => instruction.Destination,
                M68kJitOperation.Cmp => instruction.Source,
                M68kJitOperation.BitImmediate or M68kJitOperation.BitDynamic when instruction.Variant == 0 => instruction.Destination,
                _ => M68kDecodedEa.None
            };

            return IsV2FastReadOnlyMemoryEa(ea);
        }

        private static bool TryGetV2StaticMemoryReadAddress(M68kDecodedEa ea, out uint address)
        {
            address = ea.Kind switch
            {
                M68kJitEaKind.AbsoluteWord => unchecked((uint)(short)ea.Extension0),
                M68kJitEaKind.AbsoluteLong => ((uint)ea.Extension0 << 16) | ea.Extension1,
                M68kJitEaKind.PcDisplacement => unchecked((uint)(ea.ExtensionAddress + (short)ea.Extension0)),
                _ => 0
            };

            return ea.Kind is M68kJitEaKind.AbsoluteWord or
                M68kJitEaKind.AbsoluteLong or
                M68kJitEaKind.PcDisplacement;
        }

        private static bool IsV2FastReadOnlyMemoryEa(M68kDecodedEa ea)
            => ea.Kind is M68kJitEaKind.AddressIndirect or
                M68kJitEaKind.AddressDisplacement or
                M68kJitEaKind.AddressIndex or
                M68kJitEaKind.AbsoluteWord or
                M68kJitEaKind.AbsoluteLong or
                M68kJitEaKind.PcDisplacement or
                M68kJitEaKind.PcIndex;

        private static bool IsV2AddressOnlyEa(M68kDecodedEa ea)
            => ea.Kind is M68kJitEaKind.AddressIndirect or
                M68kJitEaKind.AddressDisplacement or
                M68kJitEaKind.AddressIndex or
                M68kJitEaKind.AbsoluteWord or
                M68kJitEaKind.AbsoluteLong or
                M68kJitEaKind.PcDisplacement or
                M68kJitEaKind.PcIndex;

        private static bool IsV2BranchInstruction(M68kDecodedInstruction instruction)
            => instruction.Operation is M68kJitOperation.Bra or M68kJitOperation.Bcc or M68kJitOperation.Dbcc or
                M68kJitOperation.M68040Fbcc or M68kJitOperation.M68040Fdbcc or
                M68kJitOperation.Jmp;

        private static bool IsV2TerminalBusControlInstruction(M68kDecodedInstruction instruction)
            => instruction.Operation is M68kJitOperation.Jsr or
                M68kJitOperation.Bsr or
                M68kJitOperation.Rts or
                M68kJitOperation.OriToSr or
                M68kJitOperation.AndiToSr or
                M68kJitOperation.EoriToSr or
                M68kJitOperation.MoveToSr;

        private static void GetV2RegisterMasks(
            ReadOnlySpan<M68kDecodedInstruction> instructions,
            out int loadDataRegisters,
            out int loadAddressRegisters,
            out int dirtyDataRegisters,
            out int dirtyAddressRegisters)
        {
            loadDataRegisters = 0;
            loadAddressRegisters = 0;
            dirtyDataRegisters = 0;
            dirtyAddressRegisters = 0;
            for (var i = 0; i < instructions.Length; i++)
            {
                MarkV2DirtyRegisterMasks(
                    instructions[i],
                    ref dirtyDataRegisters,
                    ref dirtyAddressRegisters);
                MarkV2LoadRegisterMasks(
                    instructions[i],
                    ref loadDataRegisters,
                    ref loadAddressRegisters);
            }

            loadDataRegisters |= dirtyDataRegisters;
            loadAddressRegisters |= dirtyAddressRegisters;
        }

        internal static M68000MicrosequenceDescriptor GetClassicM68000Microsequence(in M68kDecodedInstruction instruction)
            => GetClassicM68000MicrosequenceCore(in instruction)
                .WithFamily(M68kInstructionClassifier.GetFamily(instruction.Opcode));

        private static M68000MicrosequenceDescriptor GetClassicM68000MicrosequenceCore(in M68kDecodedInstruction instruction)
        {
            var microsequence = M68kOpcodePlanTable.PackedPlans[instruction.Opcode].Microsequence;
            if (instruction.ExtensionCount == 0 && instruction.Size == M68kOperandSize.Word)
            {
                if (microsequence == M68000MicrosequenceClass.MoveSourceReadThenFinalPrefetch &&
                    instruction.Source.Kind == M68kJitEaKind.AddressIndirect &&
                    instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                {
                    return new(M68000CompiledMicrosequenceKind.MoveWordIndirectToData);
                }

                if (microsequence == M68000MicrosequenceClass.MoveSourceReadThenFinalPrefetch &&
                    instruction.Source.Kind == M68kJitEaKind.AddressPostincrement &&
                    instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                {
                    return new(M68000CompiledMicrosequenceKind.MoveWordPostincrementToData);
                }

                if (microsequence == M68000MicrosequenceClass.MoveWriteThenFinalPrefetch &&
                    instruction.Source.Kind == M68kJitEaKind.DataRegister &&
                    instruction.Destination.Kind == M68kJitEaKind.AddressPostincrement)
                {
                    return new(M68000CompiledMicrosequenceKind.MoveWordDataToPostincrement);
                }

                if (microsequence == M68000MicrosequenceClass.MoveSourceReadWriteThenFinalPrefetch &&
                    instruction.Source.Kind == M68kJitEaKind.AddressIndirect &&
                    instruction.Destination.Kind == M68kJitEaKind.AddressIndirect)
                {
                    return new(M68000CompiledMicrosequenceKind.MoveWordIndirectToIndirect);
                }

                if (microsequence == M68000MicrosequenceClass.MoveSourceReadWriteThenFinalPrefetch &&
                    instruction.Source.Kind is M68kJitEaKind.AddressIndirect or M68kJitEaKind.AddressPostincrement &&
                    instruction.Destination.Kind is M68kJitEaKind.AddressIndirect or M68kJitEaKind.AddressPostincrement)
                {
                    return new(M68000CompiledMicrosequenceKind.MoveWordMemoryPostincrement);
                }
            }

            if (instruction.ExtensionCount == 0 && instruction.Size == M68kOperandSize.Byte)
            {
                if (microsequence == M68000MicrosequenceClass.MoveSourceReadThenFinalPrefetch &&
                    instruction.Source.Kind == M68kJitEaKind.AddressIndirect &&
                    instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                {
                    return new(M68000CompiledMicrosequenceKind.MoveByteIndirectToData);
                }

                if (microsequence == M68000MicrosequenceClass.MoveSourceReadThenFinalPrefetch &&
                    instruction.Source.Kind == M68kJitEaKind.AddressPostincrement &&
                    instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                {
                    return new(M68000CompiledMicrosequenceKind.MoveBytePostincrementToData);
                }

                if (microsequence == M68000MicrosequenceClass.MoveWriteThenFinalPrefetch &&
                    instruction.Source.Kind == M68kJitEaKind.DataRegister &&
                    instruction.Destination.Kind == M68kJitEaKind.AddressPostincrement)
                {
                    return new(M68000CompiledMicrosequenceKind.MoveByteDataToPostincrement);
                }

                if (microsequence == M68000MicrosequenceClass.MoveSourceReadWriteThenFinalPrefetch &&
                    instruction.Source.Kind == M68kJitEaKind.AddressIndirect &&
                    instruction.Destination.Kind == M68kJitEaKind.AddressIndirect)
                {
                    return new(M68000CompiledMicrosequenceKind.MoveByteIndirectToIndirect);
                }

                if (microsequence == M68000MicrosequenceClass.MoveSourceReadWriteThenFinalPrefetch &&
                    instruction.Source.Kind is M68kJitEaKind.AddressIndirect or M68kJitEaKind.AddressPostincrement &&
                    instruction.Destination.Kind is M68kJitEaKind.AddressIndirect or M68kJitEaKind.AddressPostincrement)
                {
                    return new(M68000CompiledMicrosequenceKind.MoveByteMemoryPostincrement);
                }
            }

            if (instruction.ExtensionCount == 1 &&
                instruction.Size == M68kOperandSize.Word &&
                microsequence == M68000MicrosequenceClass.MoveSourceReadThenFinalPrefetch &&
                instruction.Source.Kind == M68kJitEaKind.AddressDisplacement &&
                instruction.Destination.Kind == M68kJitEaKind.DataRegister)
            {
                return new(M68000CompiledMicrosequenceKind.MoveWordDisplacementToData);
            }

            if (instruction.ExtensionCount == 1 &&
                instruction.Size == M68kOperandSize.Word &&
                microsequence == M68000MicrosequenceClass.MoveWriteThenFinalPrefetch &&
                instruction.Source.Kind == M68kJitEaKind.DataRegister &&
                instruction.Destination.Kind == M68kJitEaKind.AddressDisplacement)
            {
                return new(M68000CompiledMicrosequenceKind.MoveWordDataToDisplacement);
            }

            if (instruction.ExtensionCount == 1 &&
                instruction.Size == M68kOperandSize.Byte &&
                microsequence == M68000MicrosequenceClass.MoveSourceReadThenFinalPrefetch &&
                instruction.Source.Kind == M68kJitEaKind.AddressDisplacement &&
                instruction.Destination.Kind == M68kJitEaKind.DataRegister)
            {
                return new(M68000CompiledMicrosequenceKind.MoveByteDisplacementToData);
            }

            if (instruction.ExtensionCount == 1 &&
                instruction.Size == M68kOperandSize.Byte &&
                microsequence == M68000MicrosequenceClass.MoveWriteThenFinalPrefetch &&
                instruction.Source.Kind == M68kJitEaKind.DataRegister &&
                instruction.Destination.Kind == M68kJitEaKind.AddressDisplacement)
            {
                return new(M68000CompiledMicrosequenceKind.MoveByteDataToDisplacement);
            }

            if (instruction.ExtensionCount == 0 &&
                instruction.Size == M68kOperandSize.Word &&
                microsequence == M68000MicrosequenceClass.MovePrefetchThenPredecrementWrite &&
                instruction.Source.Kind == M68kJitEaKind.DataRegister &&
                instruction.Destination.Kind == M68kJitEaKind.AddressPredecrement)
            {
                return new(M68000CompiledMicrosequenceKind.MoveWordDataToPredecrement);
            }

            if (instruction.ExtensionCount == 0 &&
                instruction.Size == M68kOperandSize.Byte &&
                microsequence == M68000MicrosequenceClass.MovePrefetchThenPredecrementWrite &&
                instruction.Source.Kind == M68kJitEaKind.DataRegister &&
                instruction.Destination.Kind == M68kJitEaKind.AddressPredecrement)
            {
                return new(M68000CompiledMicrosequenceKind.MoveByteDataToPredecrement);
            }

            if (instruction.ExtensionCount == 0 &&
                instruction.Size == M68kOperandSize.Word &&
                microsequence == M68000MicrosequenceClass.MovePrefetchThenPredecrementWrite &&
                instruction.Source.Kind is M68kJitEaKind.AddressIndirect or M68kJitEaKind.AddressPostincrement &&
                instruction.Destination.Kind == M68kJitEaKind.AddressPredecrement)
            {
                return new(M68000CompiledMicrosequenceKind.MoveWordMemoryToPredecrement);
            }

            if (instruction.ExtensionCount == 0 &&
                instruction.Size == M68kOperandSize.Byte &&
                microsequence == M68000MicrosequenceClass.MovePrefetchThenPredecrementWrite &&
                instruction.Source.Kind is M68kJitEaKind.AddressIndirect or M68kJitEaKind.AddressPostincrement &&
                instruction.Destination.Kind == M68kJitEaKind.AddressPredecrement)
            {
                return new(M68000CompiledMicrosequenceKind.MoveByteMemoryToPredecrement);
            }

            if (instruction.ExtensionCount == 1 &&
                instruction.Size == M68kOperandSize.Word &&
                microsequence == M68000MicrosequenceClass.MovePrefetchThenPredecrementWrite &&
                instruction.Source.Kind == M68kJitEaKind.AddressDisplacement &&
                instruction.Destination.Kind == M68kJitEaKind.AddressPredecrement)
            {
                return new(M68000CompiledMicrosequenceKind.MoveWordDisplacementToPredecrement);
            }

            if (instruction.ExtensionCount == 1 &&
                instruction.Size == M68kOperandSize.Byte &&
                microsequence == M68000MicrosequenceClass.MovePrefetchThenPredecrementWrite &&
                instruction.Source.Kind == M68kJitEaKind.AddressDisplacement &&
                instruction.Destination.Kind == M68kJitEaKind.AddressPredecrement)
            {
                return new(M68000CompiledMicrosequenceKind.MoveByteDisplacementToPredecrement);
            }

            if (instruction.ExtensionCount == 0 &&
                !instruction.Source.IsMemory &&
                !instruction.Destination.IsMemory &&
                IsClassicM68000SequentialRegisterOperation(instruction.Operation))
            {
                return new(M68000CompiledMicrosequenceKind.Sequential);
            }

            if (instruction.ExtensionCount == 1 &&
                !instruction.Source.IsMemory &&
                !instruction.Destination.IsMemory &&
                IsClassicM68000SequentialExtensionOperation(instruction.Operation))
            {
                return new(M68000CompiledMicrosequenceKind.SequentialOneExtension);
            }

            if (instruction.ExtensionCount == 1 &&
                instruction.Operation == M68kJitOperation.Move &&
                instruction.Source.Kind == M68kJitEaKind.Immediate &&
                instruction.Destination.Kind == M68kJitEaKind.DataRegister &&
                instruction.Size is M68kOperandSize.Byte or M68kOperandSize.Word)
            {
                return new(instruction.Size == M68kOperandSize.Word
                    ? M68000CompiledMicrosequenceKind.MoveWordImmediateToData
                    : M68000CompiledMicrosequenceKind.MoveByteImmediateToData);
            }

            if (instruction.ExtensionCount != 0 || instruction.Source.IsMemory || instruction.Destination.IsMemory)
            {
                return new(M68000CompiledMicrosequenceKind.ScalarFallback);
            }

            if (microsequence == M68000MicrosequenceClass.TakenShortBranchFullRefill)
            {
                return new(M68000CompiledMicrosequenceKind.TakenShortBranch);
            }

            return new(microsequence == M68000MicrosequenceClass.SequentialFinalPrefetch
                ? M68000CompiledMicrosequenceKind.Sequential
                : M68000CompiledMicrosequenceKind.ScalarFallback);
        }

        private static bool IsClassicM68000SequentialRegisterOperation(M68kJitOperation operation)
            => operation is
                M68kJitOperation.Nop or
                M68kJitOperation.Moveq or
                M68kJitOperation.Move or
                M68kJitOperation.Movea or
                M68kJitOperation.Tst or
                M68kJitOperation.Clr or
                M68kJitOperation.Negx or
                M68kJitOperation.Neg or
                M68kJitOperation.Not or
                M68kJitOperation.Cmp or
                M68kJitOperation.Cmpa or
                M68kJitOperation.Add or
                M68kJitOperation.Addq or
                M68kJitOperation.Sub or
                M68kJitOperation.Subq or
                M68kJitOperation.Abcd or
                M68kJitOperation.Sbcd or
                M68kJitOperation.And or
                M68kJitOperation.Or or
                M68kJitOperation.Eor or
                M68kJitOperation.ExtWord or
                M68kJitOperation.ExtLong or
                M68kJitOperation.Swap or
                M68kJitOperation.Exg or
                M68kJitOperation.ShiftRegister or
                M68kJitOperation.BitDynamic or
                M68kJitOperation.Mulu or
                M68kJitOperation.Muls or
                M68kJitOperation.Divu or
                M68kJitOperation.Divs;

        private static bool IsClassicM68000SequentialExtensionOperation(M68kJitOperation operation)
            => operation is
                M68kJitOperation.Cmpi or
                M68kJitOperation.Addi or
                M68kJitOperation.Subi or
                M68kJitOperation.Andi or
                M68kJitOperation.Ori or
                M68kJitOperation.Eori or
                M68kJitOperation.BitImmediate or
                M68kJitOperation.Mulu or
                M68kJitOperation.Muls or
                M68kJitOperation.Divu or
                M68kJitOperation.Divs;

        private static bool RequiresPipelineAwareM68000Delegate(
            M68kDecodedInstruction[]? instructions,
            bool pureCpuBatchEligible)
        {
            if (instructions == null)
            {
                return false;
            }

            for (var i = 0; i < instructions.Length; i++)
            {
                var instruction = instructions[i];
                if (instruction.Operation == M68kJitOperation.Pea)
                {
                    return true;
                }

                if (!pureCpuBatchEligible)
                {
                    continue;
                }

                if (instruction.Operation is
                    M68kJitOperation.BitImmediate or
                    M68kJitOperation.BitDynamic)
                {
                    return true;
                }

                if ((instruction.Operation is M68kJitOperation.Divu or M68kJitOperation.Divs) &&
                    !(instruction.Source.Kind == M68kJitEaKind.Immediate &&
                        (instruction.Source.Immediate & 0xFFFFu) == 0))
                {
                    return true;
                }
            }

            return false;
        }

        private static M68000V2PipelineMode GetM68000V2PipelineMode(
            M68kDecodedInstruction[]? instructions, bool pure, bool hasInternalLoop)
        {
            if (pure && instructions != null && CanPreserveM68000RegisterPipeline(instructions))
                return M68000V2PipelineMode.Preserve;

            return hasInternalLoop && RequiresPipelineAwareM68000Delegate(instructions, pure)
                ? M68000V2PipelineMode.Classic
                : M68000V2PipelineMode.Discard;
        }

        private static bool CanPreserveM68000RegisterPipeline(M68kDecodedInstruction[] instructions)
        {
            var requiresPipeline = false;
            foreach (var instruction in instructions)
            {
                if (instruction.Source.IsMemory || instruction.Destination.IsMemory)
                    return false;

                if (instruction.Operation is M68kJitOperation.Divu or M68kJitOperation.Divs or
                    M68kJitOperation.BitImmediate or M68kJitOperation.BitDynamic)
                    requiresPipeline = true;
                else if (instruction.Operation is not (M68kJitOperation.Nop or M68kJitOperation.Moveq or
                    M68kJitOperation.Clr or M68kJitOperation.Bra))
                    return false;

                var kind = GetClassicM68000MicrosequenceCore(in instruction).Kind;
                if (instruction.Operation == M68kJitOperation.Bra
                    ? kind != M68000CompiledMicrosequenceKind.TakenShortBranch || (GetBranchTarget(instruction) & 1) != 0
                    : kind is not (M68000CompiledMicrosequenceKind.Sequential or M68000CompiledMicrosequenceKind.SequentialOneExtension))
                {
                    return false;
                }
            }

            return requiresPipeline;
        }

        private static void MarkV2DirtyRegisterMasks(
            M68kDecodedInstruction instruction,
            ref int dirtyDataRegisters,
            ref int dirtyAddressRegisters)
        {
            MarkV2EaSideEffectDirty(instruction.Source, ref dirtyAddressRegisters);
            MarkV2EaSideEffectDirty(instruction.Destination, ref dirtyAddressRegisters);
            switch (instruction.Operation)
            {
                case M68kJitOperation.Moveq:
                case M68kJitOperation.Mulu:
                case M68kJitOperation.Muls:
                case M68kJitOperation.Divu:
                case M68kJitOperation.Divs:
                case M68kJitOperation.ExtWord:
                case M68kJitOperation.ExtLong:
                case M68kJitOperation.Swap:
                case M68kJitOperation.ShiftRegister:
                    MarkV2DataRegisterDirty(instruction.Register, ref dirtyDataRegisters);
                    return;
                case M68kJitOperation.Move:
                    if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                    {
                        MarkV2DataRegisterDirty(instruction.Destination.Register, ref dirtyDataRegisters);
                    }

                    return;
                case M68kJitOperation.Movea:
                case M68kJitOperation.Lea:
                    MarkV2AddressRegisterDirty(instruction.Destination.Kind == M68kJitEaKind.AddressRegister
                        ? instruction.Destination.Register
                        : instruction.Register, ref dirtyAddressRegisters);
                    return;
                case M68kJitOperation.Addq:
                case M68kJitOperation.Subq:
                    if (instruction.Destination.Kind == M68kJitEaKind.AddressRegister)
                    {
                        MarkV2AddressRegisterDirty(instruction.Destination.Register, ref dirtyAddressRegisters);
                    }
                    else if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                    {
                        MarkV2DataRegisterDirty(instruction.Destination.Register, ref dirtyDataRegisters);
                    }

                    return;
                case M68kJitOperation.Add:
                case M68kJitOperation.Sub:
                    if (instruction.Variant == 2)
                    {
                        MarkV2AddressRegisterDirty(instruction.Register, ref dirtyAddressRegisters);
                    }
                    else if (instruction.Variant == 0)
                    {
                        MarkV2DataRegisterDirty(instruction.Register, ref dirtyDataRegisters);
                    }

                    return;
                case M68kJitOperation.Clr:
                case M68kJitOperation.Negx:
                case M68kJitOperation.Neg:
                case M68kJitOperation.Not:
                case M68kJitOperation.Addi:
                case M68kJitOperation.Subi:
                case M68kJitOperation.Andi:
                case M68kJitOperation.Ori:
                case M68kJitOperation.Eori:
                    if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                    {
                        MarkV2DataRegisterDirty(instruction.Destination.Register, ref dirtyDataRegisters);
                    }

                    return;
                case M68kJitOperation.And:
                case M68kJitOperation.Or:
                    if (instruction.Variant == 0)
                    {
                        MarkV2DataRegisterDirty(instruction.Register, ref dirtyDataRegisters);
                    }
                    else if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                    {
                        MarkV2DataRegisterDirty(instruction.Destination.Register, ref dirtyDataRegisters);
                    }

                    return;
                case M68kJitOperation.Eor:
                    if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                    {
                        MarkV2DataRegisterDirty(instruction.Destination.Register, ref dirtyDataRegisters);
                    }

                    return;
                case M68kJitOperation.Abcd:
                case M68kJitOperation.Sbcd:
                case M68kJitOperation.Nbcd:
                    if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                    {
                        MarkV2DataRegisterDirty(instruction.Destination.Register, ref dirtyDataRegisters);
                    }

                    return;
                case M68kJitOperation.Exg:
                    if (instruction.Variant == 0)
                    {
                        MarkV2DataRegisterDirty(instruction.Register, ref dirtyDataRegisters);
                        MarkV2DataRegisterDirty(instruction.QuickValue, ref dirtyDataRegisters);
                    }
                    else if (instruction.Variant == 1)
                    {
                        MarkV2AddressRegisterDirty(instruction.Register, ref dirtyAddressRegisters);
                        MarkV2AddressRegisterDirty(instruction.QuickValue, ref dirtyAddressRegisters);
                    }
                    else
                    {
                        MarkV2DataRegisterDirty(instruction.Register, ref dirtyDataRegisters);
                        MarkV2AddressRegisterDirty(instruction.QuickValue, ref dirtyAddressRegisters);
                    }

                    return;
                case M68kJitOperation.BitImmediate:
                case M68kJitOperation.BitDynamic:
                    if (instruction.Variant != 0 &&
                        instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                    {
                        MarkV2DataRegisterDirty(instruction.Destination.Register, ref dirtyDataRegisters);
                    }

                    return;
                case M68kJitOperation.Dbcc:
                case M68kJitOperation.M68040Fdbcc:
                    MarkV2DataRegisterDirty(instruction.Register, ref dirtyDataRegisters);
                    return;
                case M68kJitOperation.M68040Fscc:
                    MarkV2DataRegisterDirty(instruction.Register, ref dirtyDataRegisters);
                    return;
            }
        }

        private static void MarkV2EaSideEffectDirty(M68kDecodedEa ea, ref int dirtyAddressRegisters)
        {
            if (ea.Kind is M68kJitEaKind.AddressPostincrement or M68kJitEaKind.AddressPredecrement)
            {
                MarkV2AddressRegisterDirty(ea.Register, ref dirtyAddressRegisters);
            }
        }

        private static void MarkV2LoadRegisterMasks(
            M68kDecodedInstruction instruction,
            ref int loadDataRegisters,
            ref int loadAddressRegisters)
        {
            MarkV2EaRegisterReferences(instruction.Source, ref loadDataRegisters, ref loadAddressRegisters);
            MarkV2EaRegisterReferences(instruction.Destination, ref loadDataRegisters, ref loadAddressRegisters);
            switch (instruction.Operation)
            {
                case M68kJitOperation.Add:
                case M68kJitOperation.Sub:
                    if (instruction.Variant == 2)
                    {
                        MarkV2AddressRegisterDirty(instruction.Register, ref loadAddressRegisters);
                    }
                    else
                    {
                        MarkV2DataRegisterDirty(instruction.Register, ref loadDataRegisters);
                    }

                    return;
                case M68kJitOperation.Cmp:
                    MarkV2DataRegisterDirty(instruction.Register, ref loadDataRegisters);
                    return;
                case M68kJitOperation.Cmpa:
                    MarkV2AddressRegisterDirty(instruction.Register, ref loadAddressRegisters);
                    return;
                case M68kJitOperation.And:
                case M68kJitOperation.Or:
                    if (instruction.Variant == 0)
                    {
                        MarkV2DataRegisterDirty(instruction.Register, ref loadDataRegisters);
                    }
                    else
                    {
                        MarkV2DataRegisterDirty(instruction.Register, ref loadDataRegisters);
                        if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                        {
                            MarkV2DataRegisterDirty(instruction.Destination.Register, ref loadDataRegisters);
                        }
                    }

                    return;
                case M68kJitOperation.Eor:
                    MarkV2DataRegisterDirty(instruction.Register, ref loadDataRegisters);
                    if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                    {
                        MarkV2DataRegisterDirty(instruction.Destination.Register, ref loadDataRegisters);
                    }

                    return;
                case M68kJitOperation.Abcd:
                case M68kJitOperation.Sbcd:
                    MarkV2DataRegisterDirty(instruction.Source.Register, ref loadDataRegisters);
                    MarkV2DataRegisterDirty(instruction.Destination.Register, ref loadDataRegisters);
                    return;
                case M68kJitOperation.Nbcd:
                    MarkV2DataRegisterDirty(instruction.Destination.Register, ref loadDataRegisters);
                    return;
                case M68kJitOperation.Mulu:
                case M68kJitOperation.Muls:
                case M68kJitOperation.Divu:
                case M68kJitOperation.Divs:
                    MarkV2DataRegisterDirty(instruction.Register, ref loadDataRegisters);
                    return;
                case M68kJitOperation.ExtWord:
                case M68kJitOperation.ExtLong:
                case M68kJitOperation.Swap:
                case M68kJitOperation.Not:
                case M68kJitOperation.Negx:
                case M68kJitOperation.Neg:
                    MarkV2DataRegisterDirty(instruction.Register >= 0
                        ? instruction.Register
                        : instruction.Destination.Register, ref loadDataRegisters);
                    return;
                case M68kJitOperation.ShiftRegister:
                    MarkV2DataRegisterDirty(instruction.Register, ref loadDataRegisters);
                    if ((instruction.Variant & 8) != 0)
                    {
                        MarkV2DataRegisterDirty(instruction.QuickValue, ref loadDataRegisters);
                    }

                    return;
                case M68kJitOperation.Exg:
                    if (instruction.Variant == 0)
                    {
                        MarkV2DataRegisterDirty(instruction.Register, ref loadDataRegisters);
                        MarkV2DataRegisterDirty(instruction.QuickValue, ref loadDataRegisters);
                    }
                    else if (instruction.Variant == 1)
                    {
                        MarkV2AddressRegisterDirty(instruction.Register, ref loadAddressRegisters);
                        MarkV2AddressRegisterDirty(instruction.QuickValue, ref loadAddressRegisters);
                    }
                    else
                    {
                        MarkV2DataRegisterDirty(instruction.Register, ref loadDataRegisters);
                        MarkV2AddressRegisterDirty(instruction.QuickValue, ref loadAddressRegisters);
                    }

                    return;
                case M68kJitOperation.BitImmediate:
                    if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                    {
                        MarkV2DataRegisterDirty(instruction.Destination.Register, ref loadDataRegisters);
                    }

                    return;
                case M68kJitOperation.BitDynamic:
                    MarkV2DataRegisterDirty(instruction.Register, ref loadDataRegisters);
                    if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
                    {
                        MarkV2DataRegisterDirty(instruction.Destination.Register, ref loadDataRegisters);
                    }

                    return;
                case M68kJitOperation.Dbcc:
                case M68kJitOperation.M68040Fdbcc:
                    MarkV2DataRegisterDirty(instruction.Register, ref loadDataRegisters);
                    return;
                case M68kJitOperation.M68040Fscc:
                    MarkV2DataRegisterDirty(instruction.Register, ref loadDataRegisters);
                    return;
            }
        }

        private static void MarkV2EaRegisterReferences(
            M68kDecodedEa ea,
            ref int loadDataRegisters,
            ref int loadAddressRegisters)
        {
            switch (ea.Kind)
            {
                case M68kJitEaKind.DataRegister:
                    MarkV2DataRegisterDirty(ea.Register, ref loadDataRegisters);
                    return;
                case M68kJitEaKind.AddressRegister:
                case M68kJitEaKind.AddressIndirect:
                case M68kJitEaKind.AddressPostincrement:
                case M68kJitEaKind.AddressPredecrement:
                case M68kJitEaKind.AddressDisplacement:
                    MarkV2AddressRegisterDirty(ea.Register, ref loadAddressRegisters);
                    return;
                case M68kJitEaKind.AddressIndex:
                    MarkV2AddressRegisterDirty(ea.Register, ref loadAddressRegisters);
                    MarkV2IndexRegisterReference(ea.Extension0, ref loadDataRegisters, ref loadAddressRegisters);
                    return;
                case M68kJitEaKind.PcIndex:
                    MarkV2IndexRegisterReference(ea.Extension0, ref loadDataRegisters, ref loadAddressRegisters);
                    return;
            }
        }

        private static void MarkV2IndexRegisterReference(
            ushort extension,
            ref int loadDataRegisters,
            ref int loadAddressRegisters)
        {
            var indexRegister = (extension >> 12) & 7;
            if ((extension & 0x8000) != 0)
            {
                MarkV2AddressRegisterDirty(indexRegister, ref loadAddressRegisters);
            }
            else
            {
                MarkV2DataRegisterDirty(indexRegister, ref loadDataRegisters);
            }
        }

        private static void MarkV2DataRegisterDirty(int register, ref int dirtyDataRegisters)
        {
            if ((uint)register < 8)
            {
                dirtyDataRegisters |= 1 << register;
            }
        }

        private static void MarkV2AddressRegisterDirty(int register, ref int dirtyAddressRegisters)
        {
            if ((uint)register < 8)
            {
                dirtyAddressRegisters |= 1 << register;
            }
        }

        private static CompiledTrace CompileV2(
            uint root,
            V2TraceTier tier,
            M68kDecodedInstruction[] instructions,
            uint codeStart,
            int byteLength,
            bool pureCpuBatchEligible,
            bool fastReadOnlyBatchEligible,
            bool busGraphEnabled,
            bool useM68000MemoryHelpers,
            bool m68040TranslationChecksEnabled,
            bool m68040DirectRamEnabled,
            bool guardCodeWrites,
            bool minimalCycleTiming,
            bool fastRamFusion = false)
        {
            if (m68040TranslationChecksEnabled)
            {
                fastReadOnlyBatchEligible = false;
            }

            GetV2RegisterMasks(
                instructions,
                out var loadDataRegisters,
                out var loadAddressRegisters,
                out var dirtyDataRegisters,
                out var dirtyAddressRegisters);
            if (guardCodeWrites || useM68000MemoryHelpers)
            {
                foreach (var instruction in instructions)
                {
                    if (instruction.Operation is M68kJitOperation.Bsr or M68kJitOperation.Rts)
                    {
                        loadAddressRegisters |= 1 << 7;
                        dirtyAddressRegisters |= 1 << 7;
                        break;
                    }
                }
            }
            var preserveM68000Pipeline = useM68000MemoryHelpers && pureCpuBatchEligible &&
                CanPreserveM68000RegisterPipeline(instructions);
            if (!preserveM68000Pipeline && V2TraceNeedsFullEntryRegisterLoad(instructions))
            {
                loadDataRegisters = 0xFF;
                loadAddressRegisters = 0xFF;
            }

            return pureCpuBatchEligible
                ? CompileV2Pure(
                    root,
                    tier,
                    instructions,
                    codeStart,
                    byteLength,
                    fastReadOnlyBatchEligible,
                    loadDataRegisters,
                    loadAddressRegisters,
                    dirtyDataRegisters,
                    dirtyAddressRegisters,
                    m68040TranslationChecksEnabled,
                    !useM68000MemoryHelpers,
                    useM68000MemoryHelpers && !preserveM68000Pipeline,
                    preserveM68000Pipeline,
                    minimalCycleTiming,
                    fastRamFusion)
                : CompileV2BusAccessBatch(
                    root,
                    tier,
                    instructions,
                    codeStart,
                    byteLength,
                    busGraphEnabled,
                    useM68000MemoryHelpers,
                    loadDataRegisters,
                    loadAddressRegisters,
                    dirtyDataRegisters,
                    dirtyAddressRegisters,
                    m68040TranslationChecksEnabled,
                    m68040DirectRamEnabled,
                    guardCodeWrites,
                    minimalCycleTiming);
        }

        private static bool V2TraceNeedsFullEntryRegisterLoad(M68kDecodedInstruction[] instructions)
        {
            for (var i = 0; i < instructions.Length; i++)
            {
                if (instructions[i].Operation is
                    M68kJitOperation.Divu or
                    M68kJitOperation.Divs or
                    M68kJitOperation.Movem or
                    M68kJitOperation.Jsr or
                    M68kJitOperation.Bsr or
                    M68kJitOperation.Rts or
                    M68kJitOperation.OriToCcr or
                    M68kJitOperation.OriToSr or
                    M68kJitOperation.AndiToCcr or
                    M68kJitOperation.AndiToSr or
                    M68kJitOperation.EoriToCcr or
                    M68kJitOperation.EoriToSr or
                    M68kJitOperation.MoveToCcr or
                    M68kJitOperation.MoveToSr or
                    M68kJitOperation.Pea)
                {
                    return true;
                }
            }

            return false;
        }

        private static CompiledTrace CompileV2Pure(
            uint root,
            V2TraceTier tier,
            M68kDecodedInstruction[] instructions,
            uint codeStart,
            int byteLength,
            bool fastReadOnlyBatchEligible,
            int loadDataRegisters,
            int loadAddressRegisters,
            int dirtyDataRegisters,
            int dirtyAddressRegisters,
            bool m68040TranslationChecksEnabled,
            bool useM68020BriefIndexedAddressing,
            bool deferM68000CycleFloor,
            bool preserveM68000Pipeline,
            bool minimalCycleTiming,
            bool fastRamFusion)
        {
            var method = new DynamicMethod(
                "M68kV2Trace_" + tier + "_" + root.ToString("X6"),
                typeof(int),
                new[] { typeof(M68kJitCore), typeof(int), typeof(long), typeof(IM68kInstructionBoundary) },
                typeof(M68kJitCore).Module,
                skipVisibility: true);
            var il = method.GetILGenerator();
            var labels = new Label[instructions.Length];
            var addressToIndex = new Dictionary<uint, int>(instructions.Length);
            for (var i = 0; i < instructions.Length; i++)
            {
                labels[i] = il.DefineLabel();
                addressToIndex[instructions[i].ProgramCounter] = i;
            }

            var exit = il.DefineLabel();
            var returnZero = il.DefineLabel();
            var context = V2EmitContext.Create(
                il,
                minimalCycleTiming,
                loadDataRegisters,
                loadAddressRegisters,
                dirtyDataRegisters,
                dirtyAddressRegisters);
            context.SetM68020BriefIndexedAddressing(useM68020BriefIndexedAddressing);
            context.DeferOperandReadAddressUpdates = useM68020BriefIndexedAddressing;
            context.SetM68040TranslationChecks(m68040TranslationChecksEnabled);
            context.SetDeferredM68000CycleFloor(deferM68000CycleFloor);
            if (preserveM68000Pipeline)
                context.PipelineDivideOperand = il.DeclareLocal(typeof(uint));
            context.SetFpuExceptionRegisterWriteback(dirtyDataRegisters, dirtyAddressRegisters);
            var fastReadFailureLabels = new List<(Label Label, uint ProgramCounter)>();
            context.EmitLoadState(root, returnZero, loadDataRegisters, loadAddressRegisters, checkEntry: !fastRamFusion);

            if (fastRamFusion)
                EmitFastRamFusionEntry(il, context, root, labels, addressToIndex, returnZero);
            else
                il.Emit(OpCodes.Br, labels[addressToIndex[root]]);
            for (var i = 0; i < instructions.Length; i++)
            {
                var instruction = instructions[i];
                il.MarkLabel(labels[i]);
                var fastReadFailureEnabled = fastReadOnlyBatchEligible &&
                    IsV2FastReadOnlyBatchInstruction(instruction);
                var fastReadFailureLabel = fastReadFailureEnabled
                    ? il.DefineLabel()
                    : returnZero;
                context.SetFastReadOnlyFailure(
                    fastReadFailureEnabled,
                    fastReadFailureLabel);
                context.EmitCanContinuePure(exit);
                if (!useM68020BriefIndexedAddressing)
                {
                    context.EmitM68000AlignmentGuard(instruction, exit);
                }
                if (fastReadFailureEnabled)
                {
                    context.EmitSaveFastReadFailureBookkeeping();
                }

                if (preserveM68000Pipeline)
                {
                    if (instruction.Operation is M68kJitOperation.Divu or M68kJitOperation.Divs)
                    {
                        EmitV2LoadSourceValue(il, context, instruction.Source, M68kOperandSize.Word);
                        il.Emit(OpCodes.Conv_U2);
                        il.Emit(OpCodes.Dup);
                        il.Emit(OpCodes.Stloc, context.PipelineDivideOperand!);
                        il.Emit(OpCodes.Brfalse, exit);
                    }

                    context.EmitBeginM68000PipelineInstruction(instruction, exit);
                }

                context.EmitStartInstruction(instruction);
                EmitV2Instruction(
                    il,
                    context,
                    instruction,
                    labels,
                    addressToIndex,
                    exit,
                    root,
                    codeStart,
                    byteLength,
                    recordOutOfBlockSideExit: false);
                if (preserveM68000Pipeline && instruction.Operation != M68kJitOperation.Bra)
                    context.EmitRetireM68000PipelineInstruction(shortBranch: false);
                if (instruction.Operation is M68kJitOperation.Bcc or M68kJitOperation.Dbcc or
                    M68kJitOperation.M68040Fbcc or M68kJitOperation.M68040Fdbcc)
                {
                    var fallthrough = Normalize(instruction.ProgramCounter + (uint)instruction.Length);
                    EmitV2BranchToTarget(
                        il,
                        context,
                        fallthrough,
                        labels,
                        addressToIndex,
                        exit,
                        root,
                        codeStart,
                        byteLength,
                        isFallthrough: true,
                        recordOutOfBlockSideExit: false);
                }
                else if (!IsV2BranchInstruction(instruction))
                {
                    EmitV2SequentialSuccessor(
                        il,
                        instruction,
                        i,
                        instructions,
                        labels,
                        addressToIndex,
                        exit);
                }

                if (fastReadFailureEnabled)
                {
                    fastReadFailureLabels.Add((fastReadFailureLabel, instruction.ProgramCounter));
                }
            }

            foreach (var (label, programCounter) in fastReadFailureLabels)
            {
                il.MarkLabel(label);
                context.EmitRollbackFastReadFailure(programCounter, returnZero);
                context.EmitWriteback(dirtyDataRegisters, dirtyAddressRegisters);
                il.Emit(OpCodes.Ldloc, context.Executed);
                il.Emit(OpCodes.Ret);
            }

            il.MarkLabel(exit);
            context.EmitReturnZeroIfNoInstructions(returnZero);
            context.EmitWriteback(dirtyDataRegisters, dirtyAddressRegisters);
            il.Emit(OpCodes.Ldloc, context.Executed);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(returnZero);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            return (CompiledTrace)method.CreateDelegate(typeof(CompiledTrace));
        }

        private static CompiledTrace CompileV2BusAccessBatch(
            uint root,
            V2TraceTier tier,
            M68kDecodedInstruction[] instructions,
            uint codeStart,
            int byteLength,
            bool useGraph,
            bool useM68000MemoryHelpers,
            int loadDataRegisters,
            int loadAddressRegisters,
            int dirtyDataRegisters,
            int dirtyAddressRegisters,
            bool m68040TranslationChecksEnabled,
            bool m68040DirectRamEnabled,
            bool guardCodeWrites,
            bool minimalCycleTiming)
        {
            var method = new DynamicMethod(
                "M68kV2BusAccessTrace_" + tier + "_" + root.ToString("X6"),
                typeof(int),
                new[] { typeof(M68kJitCore), typeof(int), typeof(long), typeof(IM68kInstructionBoundary) },
                typeof(M68kJitCore).Module,
                skipVisibility: true);
            var il = method.GetILGenerator();
            var exit = il.DefineLabel();
            var returnZero = il.DefineLabel();
            var context = V2EmitContext.Create(
                il,
                minimalCycleTiming,
                loadDataRegisters,
                loadAddressRegisters,
                dirtyDataRegisters,
                dirtyAddressRegisters);
            context.SetM68020BriefIndexedAddressing(!useM68000MemoryHelpers);
            context.SetM68040TranslationChecks(m68040TranslationChecksEnabled);
            context.SetM68000MemoryHelpers(useM68000MemoryHelpers);
            context.SetM68040DirectRamEnabled(m68040DirectRamEnabled);
            context.ReportM68040MemoryFaults = !useM68000MemoryHelpers;
            context.DeferOperandReadAddressUpdates = !useM68000MemoryHelpers;
            context.GuardCodeWrites = guardCodeWrites;
            context.SetFpuExceptionRegisterWriteback(dirtyDataRegisters, dirtyAddressRegisters);
            context.EmitLoadState(root, returnZero, loadDataRegisters, loadAddressRegisters);

            if (useGraph)
            {
                var labels = new Label[instructions.Length];
                var addressToIndex = new Dictionary<uint, int>(instructions.Length);
                for (var i = 0; i < instructions.Length; i++)
                {
                    labels[i] = il.DefineLabel();
                    addressToIndex[instructions[i].ProgramCounter] = i;
                }

                if ((guardCodeWrites && tier == V2TraceTier.Tier3) ||
                    (useM68000MemoryHelpers && IsM68000CallGraph(instructions)))
                {
                    var returns = new HashSet<uint>();
                    foreach (var instruction in instructions)
                    {
                        if (instruction.Operation == M68kJitOperation.Bsr &&
                            addressToIndex.ContainsKey(GetBranchTarget(instruction)))
                        {
                            var continuation = GetInstructionFallthrough(instruction);
                            if (addressToIndex.ContainsKey(continuation))
                                returns.Add(continuation);
                        }
                    }

                    context.CallGraphReturns = [.. returns];
                }

                var entryPoints = guardCodeWrites && minimalCycleTiming
                    ? CollectV2RegisterRunEntries(instructions, root, context.CallGraphReturns)
                    : null;
                List<(Label Label, M68kDecodedInstruction Last, int Count)>? partialRuns = null;
                var registerBudget = entryPoints != null ? il.DeclareLocal(typeof(long)) : null;
                il.Emit(OpCodes.Br, labels[addressToIndex[root]]);
                for (var i = 0; i < instructions.Length; i++)
                {
                    var instruction = instructions[i];
                    il.MarkLabel(labels[i]);
                    context.EmitCanContinue(exit);
                    if (entryPoints != null && registerBudget != null)
                    {
                        var count = GetV2RegisterRunLength(instructions, i, entryPoints);
                        if (count >= 3)
                        {
                            partialRuns ??= new();
                            context.EmitGetRegisterRunBudget(registerBudget);
                            var lastArithmeticFlags = -1;
                            var lastExtend = -1;
                            var flagWriters = 0;
                            for (var offset = 0; offset < count; offset++)
                            {
                                var flags = WrittenRegisterRunFlags(instructions[i + offset]);
                                if (flags == 0)
                                    continue;
                                flagWriters++;
                                lastArithmeticFlags = offset;
                                if ((flags & M68kCpuState.Extend) != 0)
                                    lastExtend = offset;
                            }

                            // Every condition flag remains observable on a
                            // partial exit. Only the fully admitted register
                            // run can omit intermediate flag writers.
                            var canElideFlags = flagWriters >= 3;
                            var fullRun = il.DefineLabel();
                            var retireRun = il.DefineLabel();
                            if (canElideFlags)
                            {
                                il.Emit(OpCodes.Ldloc, registerBudget);
                                il.Emit(OpCodes.Ldc_I8, (long)count);
                                il.Emit(OpCodes.Bge, fullRun);
                            }

                            context.EmitRegisterRun = true;
                            for (var offset = 0; offset < count; offset++)
                            {
                                if (offset != 0)
                                {
                                    il.MarkLabel(labels[i + offset]);
                                    var partial = il.DefineLabel();
                                    il.Emit(OpCodes.Ldloc, registerBudget);
                                    il.Emit(OpCodes.Ldc_I8, (long)offset);
                                    il.Emit(OpCodes.Ble, partial);
                                    partialRuns.Add((partial, instructions[i + offset - 1], offset));
                                }

                                EmitV2Instruction(il, context, instructions[i + offset], labels,
                                    addressToIndex, exit, root, codeStart, byteLength,
                                    recordOutOfBlockSideExit: false);
                            }
                            if (canElideFlags)
                            {
                                il.Emit(OpCodes.Br, retireRun);
                                il.MarkLabel(fullRun);
                                for (var offset = 0; offset < count; offset++)
                                {
                                    context.OmitRegisterRunArithmeticFlags = offset != lastArithmeticFlags;
                                    context.OmitRegisterRunExtend = offset != lastExtend;
                                    EmitV2Instruction(il, context, instructions[i + offset], labels,
                                        addressToIndex, exit, root, codeStart, byteLength,
                                        recordOutOfBlockSideExit: false);
                                }
                                context.OmitRegisterRunArithmeticFlags = false;
                                context.OmitRegisterRunExtend = false;
                                il.MarkLabel(retireRun);
                            }

                            context.EmitRegisterRun = false;
                            i += count - 1;
                            context.EmitRetireRegisterRun(instructions[i], count);
                            EmitV2SequentialSuccessor(il, instructions[i], i, instructions,
                                labels, addressToIndex, exit);
                            continue;
                        }
                    }

                    if (useM68000MemoryHelpers)
                    {
                        context.EmitM68000AlignmentGuard(instruction, exit);
                    }
                    context.EmitStartInstruction(instruction);
                    EmitV2Instruction(
                        il,
                        context,
                        instruction,
                        labels,
                        addressToIndex,
                        exit,
                        root,
                        codeStart,
                        byteLength,
                        recordOutOfBlockSideExit: false);
                    if (instruction.Operation is M68kJitOperation.Bcc or M68kJitOperation.Dbcc or
                        M68kJitOperation.M68040Fbcc or M68kJitOperation.M68040Fdbcc)
                    {
                        var fallthrough = Normalize(instruction.ProgramCounter + (uint)instruction.Length);
                        EmitV2BranchToTarget(
                            il,
                            context,
                            fallthrough,
                            labels,
                            addressToIndex,
                            exit,
                            root,
                            codeStart,
                            byteLength,
                            isFallthrough: true,
                            recordOutOfBlockSideExit: false);
                    }
                    else if (!IsV2BranchInstruction(instruction))
                    {
                        EmitV2SequentialSuccessor(
                            il,
                            instruction,
                            i,
                            instructions,
                            labels,
                            addressToIndex,
                            exit);
                    }
                }

                if (partialRuns != null)
                {
                    il.Emit(OpCodes.Br, exit);
                    foreach (var partial in partialRuns)
                    {
                        il.MarkLabel(partial.Label);
                        context.EmitRetireRegisterRun(partial.Last, partial.Count);
                        il.Emit(OpCodes.Br, exit);
                    }
                }
            }
            else
            {
                foreach (var instruction in instructions)
                {
                    context.EmitCanContinue(exit);
                    if (useM68000MemoryHelpers)
                    {
                        context.EmitM68000AlignmentGuard(instruction, exit);
                    }
                    context.EmitStartInstruction(instruction);
                    EmitV2Instruction(
                        il,
                        context,
                        instruction,
                        Array.Empty<Label>(),
                        new Dictionary<uint, int>(),
                        exit,
                        root,
                        root,
                        0,
                        recordOutOfBlockSideExit: false);
                }
            }

            il.MarkLabel(exit);
            context.EmitReturnZeroIfNoInstructions(returnZero);
            context.EmitWriteback(dirtyDataRegisters, dirtyAddressRegisters);
            il.Emit(OpCodes.Ldloc, context.Executed);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(returnZero);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            return (CompiledTrace)method.CreateDelegate(typeof(CompiledTrace));
        }

        private static HashSet<uint> CollectV2RegisterRunEntries(
            M68kDecodedInstruction[] instructions, uint root, uint[]? returnAddresses)
        {
            var entries = returnAddresses == null ? new HashSet<uint>() : new HashSet<uint>(returnAddresses);
            entries.Add(root);
            for (var index = 0; index < instructions.Length; index++)
            {
                var instruction = instructions[index];
                var fallthrough = GetInstructionFallthrough(instruction);
                if ((IsV2BranchInstruction(instruction) && instruction.Operation != M68kJitOperation.Jmp) ||
                    instruction.Operation == M68kJitOperation.Bsr)
                {
                    entries.Add(GetBranchTarget(instruction));
                    entries.Add(fallthrough);
                }
                else if (index + 1 == instructions.Length ||
                         instructions[index + 1].ProgramCounter != fallthrough)
                {
                    // A branch into an instruction extension can produce
                    // overlapping decoded paths. Its successor is a new entry.
                    entries.Add(fallthrough);
                }
            }

            return entries;
        }

        private static int GetV2RegisterRunLength(
            M68kDecodedInstruction[] instructions, int start, HashSet<uint> entries)
        {
            var count = 0;
            var nextAddress = instructions[start].ProgramCounter;
            for (var i = start; i < instructions.Length && count < 8; i++)
            {
                var instruction = instructions[i];
                if (instruction.ProgramCounter != nextAddress ||
                    (count != 0 && entries.Contains(nextAddress)) ||
                    !IsV2RegisterRunInstruction(instruction))
                    break;
                count++;
                nextAddress = GetInstructionFallthrough(instruction);
            }

            return count;
        }

        private static bool IsV2RegisterRunInstruction(M68kDecodedInstruction instruction)
        {
            static bool IsRegisterOrImmediate(M68kDecodedEa ea) =>
                ea.Kind is M68kJitEaKind.None or M68kJitEaKind.DataRegister or
                    M68kJitEaKind.AddressRegister or M68kJitEaKind.Immediate;

            return IsRegisterOrImmediate(instruction.Source) && IsRegisterOrImmediate(instruction.Destination) &&
                instruction.Operation is
                    M68kJitOperation.Nop or M68kJitOperation.Moveq or M68kJitOperation.Move or
                    M68kJitOperation.Movea or M68kJitOperation.Add or M68kJitOperation.Sub or
                    M68kJitOperation.Addi or M68kJitOperation.Subi or M68kJitOperation.Addq or
                    M68kJitOperation.Subq or M68kJitOperation.Clr or M68kJitOperation.Tst or
                    M68kJitOperation.Cmp or M68kJitOperation.Cmpa or M68kJitOperation.Cmpi or
                    M68kJitOperation.Andi or M68kJitOperation.Ori or M68kJitOperation.Eori or
                    M68kJitOperation.And or M68kJitOperation.Or or M68kJitOperation.Eor or
                    M68kJitOperation.ExtWord or M68kJitOperation.ExtLong or M68kJitOperation.Swap or
                    M68kJitOperation.Exg;
        }

        private static int WrittenRegisterRunFlags(M68kDecodedInstruction instruction)
        {
            // This is reached only for register-only instructions that do
            // not consume condition flags. Address arithmetic preserves CCR.
            return instruction.Operation switch
            {
                M68kJitOperation.Nop or M68kJitOperation.Movea or M68kJitOperation.Exg => 0,
                M68kJitOperation.Add or M68kJitOperation.Sub when instruction.Variant == 2 => 0,
                M68kJitOperation.Addq or M68kJitOperation.Subq
                    when instruction.Destination.Kind == M68kJitEaKind.AddressRegister => 0,
                M68kJitOperation.Add or M68kJitOperation.Sub or M68kJitOperation.Addi or M68kJitOperation.Subi or
                    M68kJitOperation.Addq or M68kJitOperation.Subq => 0x1F,
                _ => 0x0F,
            };
        }

        private static void EmitV2Instruction(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label[] labels,
            Dictionary<uint, int> addressToIndex,
            Label exit,
            uint root,
            uint codeStart,
            int byteLength,
            bool recordOutOfBlockSideExit)
        {
            switch (instruction.Operation)
            {
                case M68kJitOperation.Nop:
                    context.EmitAddCycles(4);
                    return;
                case M68kJitOperation.Moveq:
                    EmitV2Moveq(il, context, instruction);
                    return;
                case M68kJitOperation.Move:
                    EmitV2Move(il, context, instruction);
                    return;
                case M68kJitOperation.Movea:
                    EmitV2Movea(il, context, instruction);
                    return;
                case M68kJitOperation.Lea:
                    EmitV2Lea(il, context, instruction);
                    return;
                case M68kJitOperation.Add:
                    EmitV2AddSub(il, context, instruction, add: true);
                    return;
                case M68kJitOperation.Sub:
                    EmitV2AddSub(il, context, instruction, add: false);
                    return;
                case M68kJitOperation.Addi:
                    EmitV2ImmediateArithmetic(il, context, instruction, add: true);
                    return;
                case M68kJitOperation.Subi:
                    EmitV2ImmediateArithmetic(il, context, instruction, add: false);
                    return;
                case M68kJitOperation.Addq:
                    EmitV2QuickArithmetic(il, context, instruction, add: true);
                    return;
                case M68kJitOperation.Subq:
                    EmitV2QuickArithmetic(il, context, instruction, add: false);
                    return;
                case M68kJitOperation.Clr:
                    EmitV2Clr(il, context, instruction);
                    return;
                case M68kJitOperation.Tst:
                    EmitV2Tst(il, context, instruction);
                    return;
                case M68kJitOperation.Cmp:
                    EmitV2Compare(il, context, instruction);
                    return;
                case M68kJitOperation.Cmpa:
                    EmitV2CompareAddress(il, context, instruction);
                    return;
                case M68kJitOperation.Cmpm:
                    EmitV2CompareMemory(il, context, instruction);
                    return;
                case M68kJitOperation.Cmpi:
                    EmitV2CompareImmediate(il, context, instruction);
                    return;
                case M68kJitOperation.Andi:
                    EmitV2ImmediateLogical(il, context, instruction, operation: 0);
                    return;
                case M68kJitOperation.Ori:
                    EmitV2ImmediateLogical(il, context, instruction, operation: 1);
                    return;
                case M68kJitOperation.Eori:
                    EmitV2ImmediateLogical(il, context, instruction, operation: 2);
                    return;
                case M68kJitOperation.And:
                    EmitV2Logical(il, context, instruction, operation: 0);
                    return;
                case M68kJitOperation.Or:
                    EmitV2Logical(il, context, instruction, operation: 1);
                    return;
                case M68kJitOperation.Eor:
                    EmitV2Logical(il, context, instruction, operation: 2);
                    return;
                case M68kJitOperation.Not:
                    EmitV2Not(il, context, instruction);
                    return;
                case M68kJitOperation.Neg:
                    EmitV2Neg(il, context, instruction);
                    return;
                case M68kJitOperation.Negx:
                    EmitV2Negx(il, context, instruction);
                    return;
                case M68kJitOperation.Abcd:
                    EmitV2Bcd(il, context, instruction, subtract: false);
                    return;
                case M68kJitOperation.Sbcd:
                case M68kJitOperation.Nbcd:
                    EmitV2Bcd(il, context, instruction, subtract: true);
                    return;
                case M68kJitOperation.ExtWord:
                    EmitV2Ext(il, context, instruction, M68kOperandSize.Word);
                    return;
                case M68kJitOperation.ExtLong:
                    EmitV2Ext(il, context, instruction, M68kOperandSize.Long);
                    return;
                case M68kJitOperation.Swap:
                    EmitV2Swap(il, context, instruction);
                    return;
                case M68kJitOperation.Exg:
                    EmitV2Exchange(il, context, instruction);
                    return;
                case M68kJitOperation.ShiftRegister:
                    EmitV2ShiftRegister(il, context, instruction);
                    return;
                case M68kJitOperation.Movem:
                    EmitV2Movem(il, context, instruction, exit);
                    return;
                case M68kJitOperation.Mulu:
                    EmitV2Multiply(il, context, instruction, signed: false);
                    return;
                case M68kJitOperation.Muls:
                    EmitV2Multiply(il, context, instruction, signed: true);
                    return;
                case M68kJitOperation.Divu:
                    EmitV2Divide(il, context, instruction, exit, signed: false);
                    return;
                case M68kJitOperation.Divs:
                    EmitV2Divide(il, context, instruction, exit, signed: true);
                    return;
                case M68kJitOperation.BitImmediate:
                    EmitV2BitOperation(il, context, instruction, immediateBit: true);
                    return;
                case M68kJitOperation.BitDynamic:
                    EmitV2BitOperation(il, context, instruction, immediateBit: false);
                    return;
                case M68kJitOperation.OriToCcr:
                case M68kJitOperation.OriToSr:
                case M68kJitOperation.AndiToCcr:
                case M68kJitOperation.AndiToSr:
                case M68kJitOperation.EoriToCcr:
                case M68kJitOperation.EoriToSr:
                    EmitV2StatusImmediate(il, context, instruction, exit);
                    return;
                case M68kJitOperation.MoveToCcr:
                case M68kJitOperation.MoveToSr:
                    EmitV2MoveToStatus(il, context, instruction, exit);
                    return;
                case M68kJitOperation.Pea:
                    EmitV2Pea(il, context, instruction);
                    return;
                case M68kJitOperation.M68040Move16:
                    EmitV2M68040Move16(il, context, instruction, exit);
                    return;
                case M68kJitOperation.M68040Fpu:
                    EmitV2M68040Fpu(il, context, instruction, exit);
                    return;
                case M68kJitOperation.M68040Fbcc:
                    EmitV2M68040Fbcc(il, context, instruction, labels, addressToIndex, exit, root, codeStart, byteLength, recordOutOfBlockSideExit);
                    return;
                case M68kJitOperation.M68040Fdbcc:
                    EmitV2M68040Fdbcc(il, context, instruction, labels, addressToIndex, exit, root, codeStart, byteLength, recordOutOfBlockSideExit);
                    return;
                case M68kJitOperation.M68040Fscc:
                    EmitV2M68040Fscc(il, context, instruction, exit);
                    return;
                case M68kJitOperation.M68040Ftrapcc:
                    EmitV2M68040Ftrapcc(il, context, instruction, exit);
                    return;
                case M68kJitOperation.Jmp:
                    EmitV2Jmp(il, context, instruction, exit, root, codeStart, byteLength, recordOutOfBlockSideExit);
                    return;
                case M68kJitOperation.Jsr:
                    EmitV2Jsr(il, context, instruction, exit, root, codeStart, byteLength);
                    return;
                case M68kJitOperation.Bra:
                    EmitV2Bra(il, context, instruction, labels, addressToIndex, exit, root, codeStart, byteLength, recordOutOfBlockSideExit);
                    return;
                case M68kJitOperation.Bsr:
                    EmitV2Bsr(il, context, instruction, labels, addressToIndex, exit, root, codeStart, byteLength);
                    return;
                case M68kJitOperation.Bcc:
                    EmitV2Bcc(il, context, instruction, labels, addressToIndex, exit, root, codeStart, byteLength, recordOutOfBlockSideExit);
                    return;
                case M68kJitOperation.Dbcc:
                    EmitV2Dbcc(il, context, instruction, labels, addressToIndex, exit, root, codeStart, byteLength, recordOutOfBlockSideExit);
                    return;
                case M68kJitOperation.Rts:
                    EmitV2Rts(il, context, labels, addressToIndex, exit, root, codeStart, byteLength);
                    return;
            }

            il.Emit(OpCodes.Br, exit);
        }

        private static void EmitV2Moveq(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var value = il.DeclareLocal(typeof(uint));
            il.Emit(OpCodes.Ldc_I4, instruction.QuickValue);
            il.Emit(OpCodes.Stloc, value);
            context.EmitStoreDataRegister(instruction.Register, value, M68kOperandSize.Long);
            context.EmitSetPendingLogic(value, M68kOperandSize.Long);
            context.EmitAddCycles(4);
        }

        private static void EmitV2Move(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            if (TryEmitV2RegisterToSimpleMemoryMove(il, context, instruction))
            {
                return;
            }

            var value = il.DeclareLocal(typeof(uint));
            EmitV2LoadSourceValue(il, context, instruction.Source, instruction.Size);
            il.Emit(OpCodes.Stloc, value);
            if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
            {
                context.EmitStoreDataRegister(instruction.Destination.Register, value, instruction.Size);
            }
            else
            {
                var address = il.DeclareLocal(typeof(uint));
                EmitV2ResolveMemoryWriteAddress(il, context, instruction.Destination, instruction.Size);
                il.Emit(OpCodes.Stloc, address);
                EmitV2StoreMemoryValue(
                    il,
                    context,
                    address,
                    value,
                    instruction.Size,
                    m68000PreWriteCycles: Math.Max(0, instruction.Length * 2 - 2));
            }

            context.EmitSetPendingLogic(value, instruction.Size);
            context.EmitAddCycles(EstimateMoveCycles(instruction.Source, instruction.Destination, instruction.Size));
            context.EmitCompleteM68000SlowWriteRetirement();
        }

        private static bool TryEmitV2RegisterToSimpleMemoryMove(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction)
        {
            if (instruction.Source.Kind is not (M68kJitEaKind.DataRegister or M68kJitEaKind.AddressRegister) ||
                instruction.Destination.Kind is not (M68kJitEaKind.AddressIndirect or M68kJitEaKind.AddressPostincrement))
            {
                return false;
            }

            var value = il.DeclareLocal(typeof(uint));
            if (instruction.Source.Kind == M68kJitEaKind.DataRegister)
            {
                context.EmitLoadDataRegister(instruction.Source.Register, instruction.Size);
            }
            else
            {
                context.EmitLoadAddressRegister(instruction.Source.Register);
                if (instruction.Size == M68kOperandSize.Word)
                {
                    EmitLoadUIntConstant(il, 0xFFFF);
                    il.Emit(OpCodes.And);
                }
            }

            il.Emit(OpCodes.Stloc, value);

            var address = il.DeclareLocal(typeof(uint));
            context.EmitLoadAddressRegister(instruction.Destination.Register);
            il.Emit(OpCodes.Stloc, address);
            if (instruction.Destination.Kind == M68kJitEaKind.AddressPostincrement)
            {
                var updated = il.DeclareLocal(typeof(uint));
                il.Emit(OpCodes.Ldloc, address);
                EmitLoadUIntConstant(il, AddressIncrement(instruction.Destination.Register, instruction.Size));
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, updated);
                context.EmitStoreAddressRegister(instruction.Destination.Register, updated);
            }

            EmitV2StoreMemoryValue(
                il,
                context,
                address,
                value,
                instruction.Size,
                m68000PreWriteCycles: Math.Max(0, instruction.Length * 2 - 2));
            context.EmitSetPendingLogic(value, instruction.Size);
            context.EmitAddCycles(EstimateMoveCycles(instruction.Source, instruction.Destination, instruction.Size));
            context.EmitCompleteM68000SlowWriteRetirement();
            return true;
        }

        private static void EmitV2Movea(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var value = il.DeclareLocal(typeof(uint));
            EmitV2LoadSourceValue(il, context, instruction.Source, instruction.Size);
            if (instruction.Size == M68kOperandSize.Word)
            {
                il.Emit(OpCodes.Conv_I2);
                il.Emit(OpCodes.Conv_U4);
            }

            il.Emit(OpCodes.Stloc, value);
            context.EmitStoreAddressRegister(instruction.Destination.Register, value);
            context.EmitAddCycles(EstimateMoveCycles(instruction.Source, instruction.Destination, instruction.Size));
        }

        private static void EmitV2Lea(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var address = il.DeclareLocal(typeof(uint));
            EmitV2ResolveAddress(il, context, instruction.Source);
            il.Emit(OpCodes.Stloc, address);
            context.EmitStoreAddressRegister(instruction.Register, address);
            context.EmitAddCycles(GetLeaCyclesForTiming(instruction.Source));
        }

        private static void EmitV2QuickArithmetic(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            bool add)
        {
            if (instruction.Destination.Kind == M68kJitEaKind.AddressRegister)
            {
                var value = il.DeclareLocal(typeof(uint));
                context.EmitLoadAddressRegister(instruction.Destination.Register);
                EmitLoadUIntConstant(il, M68kCpuState.SignExtend((uint)instruction.QuickValue, instruction.Size));
                il.Emit(add ? OpCodes.Add : OpCodes.Sub);
                il.Emit(OpCodes.Stloc, value);
                context.EmitStoreAddressRegister(instruction.Destination.Register, value);
                context.EmitAddCycles(8);
                return;
            }

            if (instruction.Destination.Kind != M68kJitEaKind.DataRegister)
            {
                var memoryDestination = il.DeclareLocal(typeof(uint));
                var memorySource = il.DeclareLocal(typeof(uint));
                var memoryResult = il.DeclareLocal(typeof(uint));
                var address = EmitV2ReadMemoryOperand(il, context, instruction.Destination, instruction.Size);
                il.Emit(OpCodes.Stloc, memoryDestination);
                il.Emit(OpCodes.Ldc_I4, instruction.QuickValue);
                il.Emit(OpCodes.Stloc, memorySource);
                EmitV2ArithmeticResult(il, memoryDestination, memorySource, memoryResult, instruction.Size, add);
                EmitV2StoreMemoryValue(il, context, address, memoryResult, instruction.Size);
                context.EmitSetPendingArithmetic(add ? V2PendingFlags.Add : V2PendingFlags.Subtract, memoryDestination, memorySource, memoryResult, instruction.Size, setExtend: true);
                context.EmitAddCycles(context.M68000MemoryHelpers
                    ? GetAluDataToEaCyclesForTiming(instruction.Destination, instruction.Size)
                    : instruction.Size == M68kOperandSize.Long ? 8 : 4);
                return;
            }

            var destination = il.DeclareLocal(typeof(uint));
            var source = il.DeclareLocal(typeof(uint));
            var result = il.DeclareLocal(typeof(uint));
            context.EmitLoadDataRegister(instruction.Destination.Register, instruction.Size);
            il.Emit(OpCodes.Stloc, destination);
            il.Emit(OpCodes.Ldc_I4, instruction.QuickValue);
            il.Emit(OpCodes.Stloc, source);
            EmitV2ArithmeticResult(il, destination, source, result, instruction.Size, add);
            context.EmitStoreDataRegister(instruction.Destination.Register, result, instruction.Size);
            context.EmitSetPendingArithmetic(add ? V2PendingFlags.Add : V2PendingFlags.Subtract, destination, source, result, instruction.Size, setExtend: true);
            context.EmitAddCycles(instruction.Size == M68kOperandSize.Long ? 8 : 4);
        }

        private static void EmitV2AddSub(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            bool add)
        {
            if (instruction.Variant == 2)
            {
                var source = il.DeclareLocal(typeof(uint));
                var result = il.DeclareLocal(typeof(uint));
                EmitV2LoadSourceValue(il, context, instruction.Source, instruction.Size);
                if (instruction.Size == M68kOperandSize.Word)
                {
                    il.Emit(OpCodes.Conv_I2);
                    il.Emit(OpCodes.Conv_U4);
                }

                il.Emit(OpCodes.Stloc, source);
                context.EmitLoadAddressRegister(instruction.Register);
                il.Emit(OpCodes.Ldloc, source);
                il.Emit(add ? OpCodes.Add : OpCodes.Sub);
                il.Emit(OpCodes.Stloc, result);
                context.EmitStoreAddressRegister(instruction.Register, result);
                context.EmitAddCycles(GetAddressArithmeticCyclesForTiming(instruction.Source, instruction.Size));
                return;
            }

            if (instruction.Variant == 1)
            {
                var memoryDestinationValue = il.DeclareLocal(typeof(uint));
                var memorySourceValue = il.DeclareLocal(typeof(uint));
                var memoryResult = il.DeclareLocal(typeof(uint));
                var address = EmitV2ReadMemoryOperand(il, context, instruction.Destination, instruction.Size);
                il.Emit(OpCodes.Stloc, memoryDestinationValue);
                context.EmitLoadDataRegister(instruction.Register, instruction.Size);
                il.Emit(OpCodes.Stloc, memorySourceValue);
                EmitV2ArithmeticResult(il, memoryDestinationValue, memorySourceValue, memoryResult, instruction.Size, add);
                EmitV2StoreMemoryValue(il, context, address, memoryResult, instruction.Size);
                context.EmitSetPendingArithmetic(add ? V2PendingFlags.Add : V2PendingFlags.Subtract, memoryDestinationValue, memorySourceValue, memoryResult, instruction.Size, setExtend: true);
                context.EmitAddCycles(GetAluDataToEaCyclesForTiming(instruction.Destination, instruction.Size));
                return;
            }

            var destination = il.DeclareLocal(typeof(uint));
            var sourceValue = il.DeclareLocal(typeof(uint));
            var arithmeticResult = il.DeclareLocal(typeof(uint));
            context.EmitLoadDataRegister(instruction.Register, instruction.Size);
            il.Emit(OpCodes.Stloc, destination);
            EmitV2LoadSourceValue(il, context, instruction.Source, instruction.Size);
            il.Emit(OpCodes.Stloc, sourceValue);
            EmitV2ArithmeticResult(il, destination, sourceValue, arithmeticResult, instruction.Size, add);
            context.EmitStoreDataRegister(instruction.Register, arithmeticResult, instruction.Size);
            context.EmitSetPendingArithmetic(add ? V2PendingFlags.Add : V2PendingFlags.Subtract, destination, sourceValue, arithmeticResult, instruction.Size, setExtend: true);
            context.EmitAddCycles(GetAluEaToDataCyclesForTiming(instruction.Source, instruction.Size));
        }

        private static void EmitV2ImmediateArithmetic(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            bool add)
        {
            var destination = il.DeclareLocal(typeof(uint));
            var source = il.DeclareLocal(typeof(uint));
            var result = il.DeclareLocal(typeof(uint));
            context.EmitLoadDataRegister(instruction.Destination.Register, instruction.Size);
            il.Emit(OpCodes.Stloc, destination);
            EmitLoadUIntConstant(il, instruction.Source.Immediate & M68kCpuState.Mask(instruction.Size));
            il.Emit(OpCodes.Stloc, source);
            EmitV2ArithmeticResult(il, destination, source, result, instruction.Size, add);
            context.EmitStoreDataRegister(instruction.Destination.Register, result, instruction.Size);
            context.EmitSetPendingArithmetic(add ? V2PendingFlags.Add : V2PendingFlags.Subtract, destination, source, result, instruction.Size, setExtend: true);
            context.EmitAddCycles(instruction.Size == M68kOperandSize.Long ? 16 : 8);
        }

        private static void EmitV2Tst(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var value = il.DeclareLocal(typeof(uint));
            if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
            {
                context.EmitLoadDataRegister(instruction.Destination.Register, instruction.Size);
            }
            else
            {
                EmitV2LoadSourceValue(il, context, instruction.Destination, instruction.Size);
            }

            il.Emit(OpCodes.Stloc, value);
            context.EmitSetPendingLogic(value, instruction.Size);
            context.EmitAddCycles(GetUnaryCyclesForTiming(M68kJitOperation.Tst, instruction.Destination, instruction.Size));
        }

        private static void EmitV2Clr(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var value = il.DeclareLocal(typeof(uint));
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, value);
            if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
            {
                context.EmitStoreDataRegister(instruction.Destination.Register, value, instruction.Size);
            }
            else
            {
                var address = il.DeclareLocal(typeof(uint));
                var destination = instruction.Destination;
                var deferPostincrement = !context.M68000MemoryHelpers && destination.Kind == M68kJitEaKind.AddressPostincrement;
                if (deferPostincrement)
                    context.EmitLoadAddressRegister(destination.Register);
                else
                    EmitV2ResolveMemoryWriteAddress(il, context, destination, instruction.Size);
                il.Emit(OpCodes.Stloc, address);
                if (context.M68000MemoryHelpers)
                {
                    EmitV2ReadMemoryValueFromAddress(il, context, address, instruction.Size);
                    il.Emit(OpCodes.Pop);
                }
                EmitV2StoreMemoryValue(il, context, address, value, instruction.Size);
                if (deferPostincrement)
                    EmitV2CommitPostincrement(il, context, destination, instruction.Size, address);
            }

            context.EmitSetPendingLogic(value, instruction.Size);
            context.EmitAddCycles(GetV2ClrCycles(instruction));
        }

        private static int GetV2ClrCycles(M68kDecodedInstruction instruction)
        {
            return GetUnaryCyclesForTiming(M68kJitOperation.Clr, instruction.Destination, instruction.Size);
        }

        private static void EmitV2Compare(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var destination = il.DeclareLocal(typeof(uint));
            var source = il.DeclareLocal(typeof(uint));
            var result = il.DeclareLocal(typeof(uint));
            context.EmitLoadDataRegister(instruction.Register, instruction.Size);
            il.Emit(OpCodes.Stloc, destination);
            EmitV2LoadSourceValue(il, context, instruction.Source, instruction.Size);
            il.Emit(OpCodes.Stloc, source);
            EmitV2ArithmeticResult(il, destination, source, result, instruction.Size, add: false);
            context.EmitSetPendingArithmetic(V2PendingFlags.Subtract, destination, source, result, instruction.Size, setExtend: false);
            context.EmitAddCycles(GetCompareCyclesForTiming(instruction.Source, instruction.Size));
        }

        private static void EmitV2CompareAddress(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var destination = il.DeclareLocal(typeof(uint));
            var source = il.DeclareLocal(typeof(uint));
            var result = il.DeclareLocal(typeof(uint));
            context.EmitLoadAddressRegister(instruction.Register);
            il.Emit(OpCodes.Stloc, destination);
            EmitV2LoadSourceValue(il, context, instruction.Source, instruction.Size);
            if (instruction.Size == M68kOperandSize.Word)
            {
                il.Emit(OpCodes.Conv_I2);
                il.Emit(OpCodes.Conv_U4);
            }

            il.Emit(OpCodes.Stloc, source);
            EmitV2ArithmeticResult(il, destination, source, result, M68kOperandSize.Long, add: false);
            context.EmitSetPendingArithmetic(V2PendingFlags.Subtract, destination, source, result, M68kOperandSize.Long, setExtend: false);
            context.EmitAddCycles(GetCompareAddressCyclesForTiming(instruction.Source, instruction.Size));
        }

        private static void EmitV2CompareMemory(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var destination = il.DeclareLocal(typeof(uint));
            var source = il.DeclareLocal(typeof(uint));
            var result = il.DeclareLocal(typeof(uint));
            EmitV2LoadSourceValue(il, context, instruction.Source, instruction.Size);
            il.Emit(OpCodes.Stloc, source);
            EmitV2LoadSourceValue(il, context, instruction.Destination, instruction.Size);
            il.Emit(OpCodes.Stloc, destination);
            EmitV2ArithmeticResult(il, destination, source, result, instruction.Size, add: false);
            context.EmitSetPendingArithmetic(V2PendingFlags.Subtract, destination, source, result, instruction.Size, setExtend: false);
            context.EmitAddCycles(instruction.Size == M68kOperandSize.Long ? 20 : 12);
        }

        private static void EmitV2CompareImmediate(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var destination = il.DeclareLocal(typeof(uint));
            var source = il.DeclareLocal(typeof(uint));
            var result = il.DeclareLocal(typeof(uint));
            if (instruction.Destination.Kind == M68kJitEaKind.DataRegister)
            {
                context.EmitLoadDataRegister(instruction.Destination.Register, instruction.Size);
            }
            else
            {
                EmitV2LoadSourceValue(il, context, instruction.Destination, instruction.Size);
            }

            il.Emit(OpCodes.Stloc, destination);
            il.Emit(OpCodes.Ldc_I4, unchecked((int)instruction.Source.Immediate));
            il.Emit(OpCodes.Stloc, source);
            EmitV2ArithmeticResult(il, destination, source, result, instruction.Size, add: false);
            context.EmitSetPendingArithmetic(V2PendingFlags.Subtract, destination, source, result, instruction.Size, setExtend: false);
            context.EmitAddCycles(GetCmpiCyclesForTiming(instruction.Destination, instruction.Size));
        }

        private static void EmitV2ImmediateLogical(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction, int operation)
        {
            if (instruction.Destination.Kind != M68kJitEaKind.DataRegister)
            {
                var destinationValue = il.DeclareLocal(typeof(uint));
                var resultValue = il.DeclareLocal(typeof(uint));
                var address = EmitV2ReadMemoryOperand(il, context, instruction.Destination, instruction.Size);
                il.Emit(OpCodes.Stloc, destinationValue);
                il.Emit(OpCodes.Ldloc, destinationValue);
                EmitLoadUIntConstant(il, instruction.Source.Immediate & M68kCpuState.Mask(instruction.Size));
                il.Emit(operation == 0 ? OpCodes.And : operation == 1 ? OpCodes.Or : OpCodes.Xor);
                EmitLoadUIntConstant(il, M68kCpuState.Mask(instruction.Size));
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Stloc, resultValue);
                EmitV2StoreMemoryValue(il, context, address, resultValue, instruction.Size);
                context.EmitSetPendingLogic(resultValue, instruction.Size);
                context.EmitAddCycles(GetImmediateAluCyclesForTiming(instruction.Destination, instruction.Size));
                return;
            }

            var result = il.DeclareLocal(typeof(uint));
            context.EmitLoadDataRegister(instruction.Destination.Register, instruction.Size);
            EmitLoadUIntConstant(il, instruction.Source.Immediate & M68kCpuState.Mask(instruction.Size));
            il.Emit(operation == 0 ? OpCodes.And : operation == 1 ? OpCodes.Or : OpCodes.Xor);
            EmitLoadUIntConstant(il, M68kCpuState.Mask(instruction.Size));
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, result);
            context.EmitStoreDataRegister(instruction.Destination.Register, result, instruction.Size);
            context.EmitSetPendingLogic(result, instruction.Size);
            context.EmitAddCycles(instruction.Size == M68kOperandSize.Long ? 16 : 8);
        }

        private static void EmitV2Logical(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction, int operation)
        {
            if (instruction.Destination.Kind != M68kJitEaKind.DataRegister &&
                (instruction.Operation == M68kJitOperation.Eor || instruction.Variant != 0))
            {
                var destinationValue = il.DeclareLocal(typeof(uint));
                var sourceValue = il.DeclareLocal(typeof(uint));
                var memoryResult = il.DeclareLocal(typeof(uint));
                var address = EmitV2ReadMemoryOperand(il, context, instruction.Destination, instruction.Size);
                il.Emit(OpCodes.Stloc, destinationValue);
                context.EmitLoadDataRegister(instruction.Register, instruction.Size);
                il.Emit(OpCodes.Stloc, sourceValue);
                il.Emit(OpCodes.Ldloc, destinationValue);
                il.Emit(OpCodes.Ldloc, sourceValue);
                il.Emit(operation == 0 ? OpCodes.And : operation == 1 ? OpCodes.Or : OpCodes.Xor);
                EmitLoadUIntConstant(il, M68kCpuState.Mask(instruction.Size));
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Stloc, memoryResult);
                EmitV2StoreMemoryValue(il, context, address, memoryResult, instruction.Size);
                context.EmitSetPendingLogic(memoryResult, instruction.Size);
                context.EmitAddCycles(GetAluDataToEaCyclesForTiming(instruction.Destination, instruction.Size));
                return;
            }

            var destinationRegister = instruction.Operation == M68kJitOperation.Eor || instruction.Variant != 0
                ? instruction.Destination.Register
                : instruction.Register;
            var result = il.DeclareLocal(typeof(uint));
            context.EmitLoadDataRegister(destinationRegister, instruction.Size);
            if (instruction.Operation == M68kJitOperation.Eor || instruction.Variant != 0)
            {
                context.EmitLoadDataRegister(instruction.Register, instruction.Size);
            }
            else
            {
                EmitV2LoadSourceValue(il, context, instruction.Source, instruction.Size);
            }

            il.Emit(operation == 0 ? OpCodes.And : operation == 1 ? OpCodes.Or : OpCodes.Xor);
            EmitLoadUIntConstant(il, M68kCpuState.Mask(instruction.Size));
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, result);
            context.EmitStoreDataRegister(destinationRegister, result, instruction.Size);
            context.EmitSetPendingLogic(result, instruction.Size);
            context.EmitAddCycles(GetAluEaToDataCyclesForTiming(instruction.Source, instruction.Size));
        }

        private static void EmitV2Not(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var value = il.DeclareLocal(typeof(uint));
            context.EmitLoadDataRegister(instruction.Destination.Register, instruction.Size);
            EmitLoadUIntConstant(il, M68kCpuState.Mask(instruction.Size));
            il.Emit(OpCodes.Xor);
            EmitLoadUIntConstant(il, M68kCpuState.Mask(instruction.Size));
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, value);
            context.EmitStoreDataRegister(instruction.Destination.Register, value, instruction.Size);
            context.EmitSetPendingLogic(value, instruction.Size);
            context.EmitAddCycles(GetUnaryCyclesForTiming(M68kJitOperation.Not, instruction.Destination, instruction.Size));
        }

        private static void EmitV2Neg(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var destination = il.DeclareLocal(typeof(uint));
            var source = il.DeclareLocal(typeof(uint));
            var result = il.DeclareLocal(typeof(uint));
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, destination);
            context.EmitLoadDataRegister(instruction.Destination.Register, instruction.Size);
            il.Emit(OpCodes.Stloc, source);
            EmitV2ArithmeticResult(il, destination, source, result, instruction.Size, add: false);
            context.EmitStoreDataRegister(instruction.Destination.Register, result, instruction.Size);
            context.EmitSetPendingArithmetic(V2PendingFlags.Subtract, destination, source, result, instruction.Size, setExtend: true);
            context.EmitAddCycles(GetUnaryCyclesForTiming(M68kJitOperation.Neg, instruction.Destination, instruction.Size));
        }

        private static void EmitV2Negx(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var source = il.DeclareLocal(typeof(uint));
            var packed = il.DeclareLocal(typeof(ulong));
            var result = il.DeclareLocal(typeof(uint));
            context.EmitMaterializePendingFlags();
            context.EmitLoadDataRegister(instruction.Destination.Register, instruction.Size);
            il.Emit(OpCodes.Stloc, source);
            il.Emit(OpCodes.Ldloc, source);
            il.Emit(OpCodes.Ldloc, context.StatusRegister);
            il.Emit(OpCodes.Ldc_I4, (int)instruction.Size);
            il.Emit(OpCodes.Call, NegxMethod);
            il.Emit(OpCodes.Stloc, packed);
            il.Emit(OpCodes.Ldloc, packed);
            il.Emit(OpCodes.Conv_U4);
            il.Emit(OpCodes.Stloc, result);
            context.EmitStoreDataRegister(instruction.Destination.Register, result, instruction.Size);
            il.Emit(OpCodes.Ldloc, packed);
            il.Emit(OpCodes.Ldc_I4, 32);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, context.StatusRegister);
            context.EmitAddCycles(GetUnaryCyclesForTiming(M68kJitOperation.Negx, instruction.Destination, instruction.Size));
        }

        private static void EmitV2Bcd(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            bool subtract)
        {
            var left = il.DeclareLocal(typeof(uint));
            var right = il.DeclareLocal(typeof(uint));
            var result = il.DeclareLocal(typeof(uint));
            var extend = il.DeclareLocal(typeof(int));
            var carry = il.DeclareLocal(typeof(bool));
            var overflow = il.DeclareLocal(typeof(bool));
            context.EmitMaterializePendingFlags();

            if (instruction.Operation == M68kJitOperation.Nbcd)
            {
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stloc, left);
                context.EmitLoadDataRegister(instruction.Destination.Register, M68kOperandSize.Byte);
                il.Emit(OpCodes.Stloc, right);
            }
            else
            {
                context.EmitLoadDataRegister(instruction.Destination.Register, M68kOperandSize.Byte);
                il.Emit(OpCodes.Stloc, left);
                context.EmitLoadDataRegister(instruction.Source.Register, M68kOperandSize.Byte);
                il.Emit(OpCodes.Stloc, right);
            }

            EmitV2LoadExtendFlag(il, context, extend);
            il.Emit(OpCodes.Ldloc, left);
            il.Emit(OpCodes.Conv_U1);
            il.Emit(OpCodes.Ldloc, right);
            il.Emit(OpCodes.Conv_U1);
            il.Emit(OpCodes.Ldloc, extend);
            il.Emit(OpCodes.Ldloca, carry);
            il.Emit(OpCodes.Ldloca, overflow);
            il.Emit(OpCodes.Call, subtract ? SubtractBcdByteWithOverflowMethod : AddBcdByteWithOverflowMethod);
            il.Emit(OpCodes.Conv_U4);
            il.Emit(OpCodes.Stloc, result);
            context.EmitStoreDataRegister(instruction.Destination.Register, result, M68kOperandSize.Byte);
            EmitV2SetBcdFlags(il, context, result, carry, overflow);
            context.EmitAddCycles(6);
        }

        private static void EmitV2LoadExtendFlag(ILGenerator il, V2EmitContext context, LocalBuilder extend)
        {
            var noExtend = il.DefineLabel();
            var done = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, context.StatusRegister);
            il.Emit(OpCodes.Ldc_I4, M68kCpuState.Extend);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brfalse, noExtend);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, extend);
            il.Emit(OpCodes.Br, done);
            il.MarkLabel(noExtend);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, extend);
            il.MarkLabel(done);
        }

        private static void EmitV2SetBcdFlags(
            ILGenerator il,
            V2EmitContext context,
            LocalBuilder result,
            LocalBuilder carry,
            LocalBuilder overflow)
        {
            var zeroResult = il.DefineLabel();
            var negativeSet = il.DefineLabel();
            var negativeDone = il.DefineLabel();
            var overflowSet = il.DefineLabel();
            var overflowDone = il.DefineLabel();
            var carrySet = il.DefineLabel();
            var carryDone = il.DefineLabel();

            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Brfalse, zeroResult);
            il.Emit(OpCodes.Ldloc, context.StatusRegister);
            il.Emit(OpCodes.Ldc_I4, unchecked((int)~M68kCpuState.Zero));
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, context.StatusRegister);
            il.MarkLabel(zeroResult);

            il.Emit(OpCodes.Ldloc, context.StatusRegister);
            il.Emit(OpCodes.Ldc_I4, unchecked((int)~(M68kCpuState.Negative | M68kCpuState.Overflow)));
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, context.StatusRegister);
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ldc_I4, 0x80);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brtrue, negativeSet);
            il.Emit(OpCodes.Br, negativeDone);
            il.MarkLabel(negativeSet);
            il.Emit(OpCodes.Ldloc, context.StatusRegister);
            il.Emit(OpCodes.Ldc_I4, M68kCpuState.Negative);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Stloc, context.StatusRegister);
            il.MarkLabel(negativeDone);

            il.Emit(OpCodes.Ldloc, overflow);
            il.Emit(OpCodes.Brtrue, overflowSet);
            il.Emit(OpCodes.Br, overflowDone);
            il.MarkLabel(overflowSet);
            il.Emit(OpCodes.Ldloc, context.StatusRegister);
            il.Emit(OpCodes.Ldc_I4, M68kCpuState.Overflow);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Stloc, context.StatusRegister);
            il.MarkLabel(overflowDone);

            il.Emit(OpCodes.Ldloc, carry);
            il.Emit(OpCodes.Brtrue, carrySet);
            il.Emit(OpCodes.Ldloc, context.StatusRegister);
            il.Emit(OpCodes.Ldc_I4, unchecked((int)~(M68kCpuState.Carry | M68kCpuState.Extend)));
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, context.StatusRegister);
            il.Emit(OpCodes.Br, carryDone);
            il.MarkLabel(carrySet);
            il.Emit(OpCodes.Ldloc, context.StatusRegister);
            il.Emit(OpCodes.Ldc_I4, M68kCpuState.Carry | M68kCpuState.Extend);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Stloc, context.StatusRegister);
            il.MarkLabel(carryDone);
        }

        private static void EmitV2Ext(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction, M68kOperandSize size)
        {
            var value = il.DeclareLocal(typeof(uint));
            if (size == M68kOperandSize.Word)
            {
                context.EmitLoadDataRegister(instruction.Register, M68kOperandSize.Byte);
                il.Emit(OpCodes.Conv_I1);
                il.Emit(OpCodes.Conv_U4);
                EmitLoadUIntConstant(il, 0xFFFF);
                il.Emit(OpCodes.And);
            }
            else
            {
                context.EmitLoadDataRegister(instruction.Register, M68kOperandSize.Word);
                il.Emit(OpCodes.Conv_I2);
                il.Emit(OpCodes.Conv_U4);
            }

            il.Emit(OpCodes.Stloc, value);
            context.EmitStoreDataRegister(instruction.Register, value, size);
            context.EmitSetPendingLogic(value, size);
            context.EmitAddCycles(4);
        }

        private static void EmitV2Swap(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var value = il.DeclareLocal(typeof(uint));
            il.Emit(OpCodes.Ldloc, context.DataRegisters[instruction.Register]);
            il.Emit(OpCodes.Stloc, value);
            il.Emit(OpCodes.Ldloc, value);
            il.Emit(OpCodes.Ldc_I4, 16);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Ldloc, value);
            il.Emit(OpCodes.Ldc_I4, 16);
            il.Emit(OpCodes.Shr_Un);
            EmitLoadUIntConstant(il, 0xFFFF);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Stloc, value);
            il.Emit(OpCodes.Ldloc, value);
            il.Emit(OpCodes.Stloc, context.DataRegisters[instruction.Register]);
            context.EmitSetPendingLogic(value, M68kOperandSize.Long);
            context.EmitAddCycles(4);
        }

        private static void EmitV2Exchange(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var left = il.DeclareLocal(typeof(uint));
            var right = il.DeclareLocal(typeof(uint));
            var leftRegisters = instruction.Variant == 1 ? context.AddressRegisters : context.DataRegisters;
            var rightRegisters = instruction.Variant == 0 ? context.DataRegisters : context.AddressRegisters;
            il.Emit(OpCodes.Ldloc, leftRegisters[instruction.Register]);
            il.Emit(OpCodes.Stloc, left);
            il.Emit(OpCodes.Ldloc, rightRegisters[instruction.QuickValue]);
            il.Emit(OpCodes.Stloc, right);
            il.Emit(OpCodes.Ldloc, right);
            il.Emit(OpCodes.Stloc, leftRegisters[instruction.Register]);
            il.Emit(OpCodes.Ldloc, left);
            il.Emit(OpCodes.Stloc, rightRegisters[instruction.QuickValue]);
            context.EmitAddCycles(6);
        }

        private static void EmitV2ShiftRegister(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            var count = il.DeclareLocal(typeof(int));
            var value = il.DeclareLocal(typeof(uint));
            var packed = il.DeclareLocal(typeof(ulong));
            context.EmitMaterializePendingFlags();
            if ((instruction.Variant & 8) != 0)
            {
                context.EmitLoadDataRegister(instruction.QuickValue, M68kOperandSize.Long);
                il.Emit(OpCodes.Ldc_I4, 63);
                il.Emit(OpCodes.And);
            }
            else
            {
                il.Emit(OpCodes.Ldc_I4, instruction.QuickValue);
            }

            il.Emit(OpCodes.Stloc, count);
            context.EmitLoadDataRegister(instruction.Register, instruction.Size);
            il.Emit(OpCodes.Stloc, value);
            il.Emit(OpCodes.Ldloc, value);
            il.Emit(OpCodes.Ldloc, context.StatusRegister);
            il.Emit(OpCodes.Ldloc, count);
            il.Emit(OpCodes.Ldc_I4, instruction.Variant);
            il.Emit(OpCodes.Ldc_I4, (int)instruction.Size);
            il.Emit(OpCodes.Call, ShiftV2RegisterMethod);
            il.Emit(OpCodes.Stloc, packed);
            il.Emit(OpCodes.Ldloc, packed);
            il.Emit(OpCodes.Conv_U4);
            il.Emit(OpCodes.Stloc, value);
            il.Emit(OpCodes.Ldloc, packed);
            il.Emit(OpCodes.Ldc_I4, 32);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, context.StatusRegister);
            context.EmitStoreDataRegister(instruction.Register, value, instruction.Size);
            if (context.MinimalCycleTiming)
            {
                context.EmitAddCycles(1);
                return;
            }

            il.Emit(OpCodes.Ldloc, context.Cycles);
            il.Emit(
                OpCodes.Ldc_I8,
                (long)(instruction.Size == M68kOperandSize.Long ? 8 : 6));
            il.Emit(OpCodes.Ldloc, count);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Ldc_I8, 2L);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, context.Cycles);
        }

        private static void EmitV2BitOperation(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            bool immediateBit)
        {
            var value = il.DeclareLocal(typeof(uint));
            var bit = il.DeclareLocal(typeof(int));
            var mask = il.DeclareLocal(typeof(uint));
            var cycles = il.DeclareLocal(typeof(int));
            var statusNotZero = il.DefineLabel();
            var memoryTarget = instruction.Destination.Kind != M68kJitEaKind.DataRegister;
            LocalBuilder? address = null;
            context.EmitMaterializePendingFlags();
            if (memoryTarget)
            {
                address = EmitV2ReadMemoryOperand(il, context, instruction.Destination, instruction.Size);
            }
            else
            {
                context.EmitLoadDataRegister(instruction.Destination.Register, M68kOperandSize.Long);
            }

            il.Emit(OpCodes.Stloc, value);
            if (immediateBit)
            {
                il.Emit(OpCodes.Ldc_I4, instruction.QuickValue & (memoryTarget ? 7 : 31));
            }
            else
            {
                context.EmitLoadDataRegister(instruction.Register, M68kOperandSize.Long);
                il.Emit(OpCodes.Ldc_I4, memoryTarget ? 7 : 31);
                il.Emit(OpCodes.And);
            }

            il.Emit(OpCodes.Stloc, bit);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldloc, bit);
            il.Emit(OpCodes.Shl);
            il.Emit(OpCodes.Stloc, mask);
            il.Emit(OpCodes.Ldloc, context.StatusRegister);
            il.Emit(OpCodes.Ldc_I4, unchecked((int)~M68kCpuState.Zero));
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, context.StatusRegister);
            il.Emit(OpCodes.Ldloc, value);
            il.Emit(OpCodes.Ldloc, mask);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brtrue, statusNotZero);
            il.Emit(OpCodes.Ldloc, context.StatusRegister);
            il.Emit(OpCodes.Ldc_I4, M68kCpuState.Zero);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Stloc, context.StatusRegister);
            il.MarkLabel(statusNotZero);
            switch (instruction.Variant)
            {
                case 1:
                    il.Emit(OpCodes.Ldloc, value);
                    il.Emit(OpCodes.Ldloc, mask);
                    il.Emit(OpCodes.Xor);
                    il.Emit(OpCodes.Stloc, value);
                    if (memoryTarget)
                    {
                        EmitV2StoreMemoryValue(il, context, address!, value, instruction.Size);
                    }
                    else
                    {
                        context.EmitStoreDataRegister(instruction.Destination.Register, value, M68kOperandSize.Long);
                    }

                    break;
                case 2:
                    il.Emit(OpCodes.Ldloc, value);
                    il.Emit(OpCodes.Ldloc, mask);
                    il.Emit(OpCodes.Not);
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Stloc, value);
                    if (memoryTarget)
                    {
                        EmitV2StoreMemoryValue(il, context, address!, value, instruction.Size);
                    }
                    else
                    {
                        context.EmitStoreDataRegister(instruction.Destination.Register, value, M68kOperandSize.Long);
                    }

                    break;
                case 3:
                    il.Emit(OpCodes.Ldloc, value);
                    il.Emit(OpCodes.Ldloc, mask);
                    il.Emit(OpCodes.Or);
                    il.Emit(OpCodes.Stloc, value);
                    if (memoryTarget)
                    {
                        EmitV2StoreMemoryValue(il, context, address!, value, instruction.Size);
                    }
                    else
                    {
                        context.EmitStoreDataRegister(instruction.Destination.Register, value, M68kOperandSize.Long);
                    }

                    break;
            }

            il.Emit(memoryTarget ? OpCodes.Ldc_I4_0 : OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldc_I4, GetEaOperandCyclesForTiming(instruction.Destination, instruction.Size));
            il.Emit(OpCodes.Ldc_I4, instruction.Variant);
            if (immediateBit)
            {
                il.Emit(OpCodes.Ldc_I4, instruction.QuickValue);
            }
            else
            {
                il.Emit(OpCodes.Ldloc, bit);
            }

            il.Emit(immediateBit ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, GetBitOperationCyclesMethod);
            il.Emit(OpCodes.Stloc, cycles);
            context.EmitAddCycles(cycles);
        }

        private static void EmitV2StatusImmediate(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label exit)
        {
            context.EmitStoreState(recordLazyWriteback: false);
            context.EmitBeginCoreInstructionCycleFloor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, (int)instruction.Operation);
            il.Emit(OpCodes.Ldc_I4, unchecked((int)instruction.Source.Immediate));
            il.Emit(OpCodes.Call, ExecuteStatusImmediateForV2BatchMethod);
            context.EmitReloadState();
            if (instruction.Operation is M68kJitOperation.OriToSr or
                M68kJitOperation.AndiToSr or
                M68kJitOperation.EoriToSr or
                M68kJitOperation.MoveToSr)
            {
                il.Emit(OpCodes.Br, exit);
            }
        }

        private static void EmitV2Pea(ILGenerator il, V2EmitContext context, M68kDecodedInstruction instruction)
        {
            context.EmitStoreState(recordLazyWriteback: false);
            context.EmitBeginCoreInstructionCycleFloor();
            if (context.ReportM68040MemoryFaults)
                il.BeginExceptionBlock();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, (int)instruction.Source.Kind);
            il.Emit(OpCodes.Ldc_I4, instruction.Source.Register);
            il.Emit(OpCodes.Ldc_I4, unchecked((int)instruction.Source.ExtensionAddress));
            il.Emit(OpCodes.Ldc_I4, instruction.Source.Extension0);
            il.Emit(OpCodes.Ldc_I4, instruction.Source.Extension1);
            il.Emit(OpCodes.Call, ExecutePeaForV2BatchMethod);
            if (context.ReportM68040MemoryFaults)
                EmitV2MemoryFaultWriteback(il, context, flushState: false);
            context.EmitReloadState();
        }

        private static void EmitV2M68040Fpu(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label exit)
        {
            if (context.EmitRegisterRun)
            {
                EmitV2M68040FpuRegisterCall(il, instruction, ExecuteBoundM68040FpuRegisterMethod);
                il.Emit(OpCodes.Brfalse, exit);
                return;
            }

            if ((M68040FpuJitKind)instruction.Variant == M68040FpuJitKind.Operation &&
                instruction.Displacement == 0)
            {
                var fastMethod = M68kOperationEmitter.GetM68040FpuFastRegisterMethod(instruction.Condition);
                var exceptionalExit = il.DefineLabel();
                var authoritative = il.DefineLabel();
                var complete = il.DefineLabel();
                if (fastMethod != null)
                {
                    EmitV2M68040FpuRegisterCall(il, instruction, fastMethod);
                    il.Emit(OpCodes.Brfalse, authoritative);
                    context.EmitAddCycles(4);
                    il.Emit(OpCodes.Br, complete);
                    il.MarkLabel(authoritative);
                }

                context.EmitStoreFpuRegisterState();
                context.EmitBeginCoreInstructionCycleFloor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4, instruction.QuickValue);
                il.Emit(OpCodes.Ldc_I4, instruction.Register);
                il.Emit(OpCodes.Ldc_I4, instruction.Condition);
                il.Emit(OpCodes.Ldc_I4, instruction.RegisterMask);
                il.Emit(OpCodes.Call, M68kOperationEmitter.GetM68040FpuRegisterMethod(instruction.Condition));
                il.Emit(OpCodes.Brfalse, exceptionalExit);
                context.EmitBranchToFpuRegisterExceptionalExit(exceptionalExit);
                context.EmitReloadFpuRegisterState();
                il.Emit(OpCodes.Br, complete);

                il.MarkLabel(exceptionalExit);
                context.EmitReloadState();
                il.Emit(OpCodes.Br, exit);
                il.MarkLabel(complete);
                return;
            }

            context.EmitStoreState(recordLazyWriteback: false);
            context.EmitBeginCoreInstructionCycleFloor();
            LocalBuilder? success = null;
            if (context.ReportM68040MemoryFaults && M68040FpuHelpers.UsesBus(instruction))
            {
                success = il.DeclareLocal(typeof(bool));
                il.BeginExceptionBlock();
            }
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, instruction.Variant);
            EmitV2EaArguments(il, instruction.Source);
            EmitV2EaArguments(il, instruction.Destination);
            il.Emit(OpCodes.Ldc_I4, instruction.Register);
            il.Emit(OpCodes.Ldc_I4, instruction.QuickValue);
            il.Emit(OpCodes.Ldc_I4, instruction.Condition);
            il.Emit(OpCodes.Ldc_I4, instruction.Displacement);
            il.Emit(OpCodes.Ldc_I4, instruction.RegisterMask);
            il.Emit(OpCodes.Call, ExecuteM68040FpuForV2BatchMethod);
            if (success != null)
            {
                il.Emit(OpCodes.Stloc, success);
                EmitV2MemoryFaultWriteback(il, context, flushState: false);
                il.Emit(OpCodes.Ldloc, success);
            }
            il.Emit(OpCodes.Brfalse, exit);
            context.EmitReloadState();
        }

        private static void EmitV2M68040FpuRegisterCall(
            ILGenerator il, M68kDecodedInstruction instruction, MethodInfo method)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, instruction.QuickValue);
            il.Emit(OpCodes.Ldc_I4, instruction.Register);
            il.Emit(OpCodes.Ldc_I4, instruction.Condition);
            EmitLoadUIntConstant(il, instruction.ProgramCounter);
            il.Emit(OpCodes.Call, method);
        }

        private static void EmitV2M68040Fbcc(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label[] labels,
            Dictionary<uint, int> addressToIndex,
            Label exit,
            uint root,
            uint codeStart,
            int byteLength,
            bool recordOutOfBlockSideExit)
        {
            // FBF has no FPSR side effects. The fixed loop charges it at retirement.
            if (context.EmitRegisterRun && instruction.Condition == 0)
                return;

            var evaluation = il.DeclareLocal(typeof(int));
            var notExceptional = il.DefineLabel();
            var notTaken = il.DefineLabel();
            context.EmitEvaluateFpuCondition(instruction.Condition);
            il.Emit(OpCodes.Stloc, evaluation);
            il.Emit(OpCodes.Ldloc, evaluation);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brfalse, notExceptional);
            EmitV2M68040ConditionalFallback(il, context, instruction, exit);

            il.MarkLabel(notExceptional);
            il.Emit(OpCodes.Ldloc, evaluation);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brfalse, notTaken);
            var target = GetBranchTarget(instruction);
            context.EmitAddCycles(10);
            context.EmitSetProgramCounter(target);
            EmitV2BranchToTarget(il, context, target, labels, addressToIndex, exit, root, codeStart, byteLength, false, recordOutOfBlockSideExit);
            il.MarkLabel(notTaken);
            context.EmitAddCycles(8);
        }

        private static void EmitV2M68040Fdbcc(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label[] labels,
            Dictionary<uint, int> addressToIndex,
            Label exit,
            uint root,
            uint codeStart,
            int byteLength,
            bool recordOutOfBlockSideExit)
        {
            var evaluation = il.DeclareLocal(typeof(int));
            var conditionFalse = il.DefineLabel();
            var expired = il.DefineLabel();
            var done = il.DefineLabel();
            var notExceptional = il.DefineLabel();
            var counter = il.DeclareLocal(typeof(uint));
            context.EmitEvaluateFpuCondition(instruction.Condition);
            il.Emit(OpCodes.Stloc, evaluation);
            il.Emit(OpCodes.Ldloc, evaluation);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brfalse, notExceptional);
            EmitV2M68040ConditionalFallback(il, context, instruction, exit);

            il.MarkLabel(notExceptional);
            il.Emit(OpCodes.Ldloc, evaluation);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brfalse, conditionFalse);
            context.EmitAddCycles(12);
            il.Emit(OpCodes.Br, done);

            il.MarkLabel(conditionFalse);
            context.EmitLoadDataRegister(instruction.Register, M68kOperandSize.Word);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            EmitLoadUIntConstant(il, 0xFFFF);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, counter);
            context.EmitStoreDataRegister(instruction.Register, counter, M68kOperandSize.Word);
            il.Emit(OpCodes.Ldloc, counter);
            EmitLoadUIntConstant(il, 0xFFFF);
            il.Emit(OpCodes.Beq, expired);
            var target = GetBranchTarget(instruction);
            context.EmitAddCycles(10);
            context.EmitSetProgramCounter(target);
            EmitV2BranchToTarget(il, context, target, labels, addressToIndex, exit, root, codeStart, byteLength, false, recordOutOfBlockSideExit);
            il.MarkLabel(expired);
            context.EmitAddCycles(14);
            il.MarkLabel(done);
        }

        private static void EmitV2M68040Fscc(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label exit)
        {
            var evaluation = il.DeclareLocal(typeof(int));
            var value = il.DeclareLocal(typeof(uint));
            var notExceptional = il.DefineLabel();
            context.EmitEvaluateFpuCondition(instruction.Condition);
            il.Emit(OpCodes.Stloc, evaluation);
            il.Emit(OpCodes.Ldloc, evaluation);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brfalse, notExceptional);
            EmitV2M68040ConditionalFallback(il, context, instruction, exit);
            il.MarkLabel(notExceptional);
            il.Emit(OpCodes.Ldloc, evaluation);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Neg);
            il.Emit(OpCodes.Ldc_I4, 0xFF);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, value);
            context.EmitStoreDataRegister(instruction.Register, value, M68kOperandSize.Byte);
            context.EmitAddCycles(4);
        }

        private static void EmitV2M68040Ftrapcc(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label exit)
        {
            var evaluation = il.DeclareLocal(typeof(int));
            var complete = il.DefineLabel();
            context.EmitEvaluateFpuCondition(instruction.Condition);
            il.Emit(OpCodes.Stloc, evaluation);
            il.Emit(OpCodes.Ldloc, evaluation);
            il.Emit(OpCodes.Brfalse, complete);
            EmitV2M68040ConditionalFallback(il, context, instruction, exit);
            il.MarkLabel(complete);
            context.EmitAddCycles(4);
            il.Emit(OpCodes.Br, exit);
        }

        private static void EmitV2M68040ConditionalFallback(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label exit)
        {
            context.EmitStoreState(recordLazyWriteback: false);
            context.EmitBeginCoreInstructionCycleFloor();
            il.Emit(OpCodes.Ldarg_0);
            EmitLoadUIntConstant(il, instruction.ProgramCounter);
            il.Emit(OpCodes.Call, ExecuteM68040FallbackForV2BatchMethod);
            il.Emit(OpCodes.Pop);
            context.EmitReloadState();
            il.Emit(OpCodes.Br, exit);
        }

        private static void EmitV2M68040Move16(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label exit)
        {
            context.EmitStoreState(recordLazyWriteback: false);
            context.EmitBeginCoreInstructionCycleFloor();
            il.Emit(OpCodes.Ldarg_0);
            EmitLoadUIntConstant(il, instruction.ProgramCounter);
            il.Emit(OpCodes.Ldc_I4, instruction.Register);
            il.Emit(OpCodes.Ldc_I4, instruction.QuickValue);
            il.Emit(OpCodes.Call, ExecuteM68040Move16ForV2BatchMethod);
            context.EmitReloadState();
            il.Emit(OpCodes.Brfalse, exit);
        }

        private static void EmitV2EaArguments(ILGenerator il, M68kDecodedEa ea)
        {
            il.Emit(OpCodes.Ldc_I4, (int)ea.Kind);
            il.Emit(OpCodes.Ldc_I4, ea.Register);
            il.Emit(OpCodes.Ldc_I4, unchecked((int)ea.ExtensionAddress));
            il.Emit(OpCodes.Ldc_I4, ea.Extension0);
            il.Emit(OpCodes.Ldc_I4, ea.Extension1);
            il.Emit(OpCodes.Ldc_I4, unchecked((int)ea.Immediate));
        }

        private static void EmitV2Movem(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label exit)
        {
            context.EmitStoreState(recordLazyWriteback: false);
            context.EmitBeginCoreInstructionCycleFloor();
            LocalBuilder? completed = null;
            if (context.ReportM68040MemoryFaults)
            {
                completed = il.DeclareLocal(typeof(bool));
                il.BeginExceptionBlock();
            }
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, (int)instruction.Source.Kind);
            il.Emit(OpCodes.Ldc_I4, instruction.Source.Register);
            il.Emit(OpCodes.Ldc_I4, unchecked((int)instruction.Source.ExtensionAddress));
            il.Emit(OpCodes.Ldc_I4, instruction.Source.Extension0);
            il.Emit(OpCodes.Ldc_I4, instruction.Source.Extension1);
            il.Emit(OpCodes.Ldc_I4, (int)instruction.Size);
            il.Emit(OpCodes.Ldc_I4, instruction.RegisterMask);
            il.Emit(OpCodes.Ldc_I4, instruction.Variant);
            il.Emit(OpCodes.Call, ExecuteCompiledMovemForV2BatchMethod);
            if (completed != null)
            {
                il.Emit(OpCodes.Stloc, completed);
                // The MOVEM helper already owns the materialized state and
                // may have loaded some registers before faulting.
                EmitV2MemoryFaultWriteback(il, context, flushState: false);
                il.Emit(OpCodes.Ldloc, completed);
            }
            il.Emit(OpCodes.Brfalse, exit);
            context.EmitReloadState();
        }

        private static void EmitV2Multiply(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            bool signed)
        {
            var source = il.DeclareLocal(typeof(uint));
            var destination = il.DeclareLocal(typeof(uint));
            var result = il.DeclareLocal(typeof(uint));
            var cycles = il.DeclareLocal(typeof(int));
            EmitV2LoadSourceValue(il, context, instruction.Source, M68kOperandSize.Word);
            EmitLoadUIntConstant(il, 0xFFFF);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, source);
            context.EmitLoadDataRegister(instruction.Register, M68kOperandSize.Word);
            EmitLoadUIntConstant(il, 0xFFFF);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, destination);
            if (signed)
            {
                il.Emit(OpCodes.Ldloc, destination);
                il.Emit(OpCodes.Conv_I2);
                il.Emit(OpCodes.Ldloc, source);
                il.Emit(OpCodes.Conv_I2);
            }
            else
            {
                il.Emit(OpCodes.Ldloc, destination);
                il.Emit(OpCodes.Ldloc, source);
            }

            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Stloc, result);
            context.EmitStoreDataRegister(instruction.Register, result, M68kOperandSize.Long);
            context.EmitSetPendingLogic(result, M68kOperandSize.Long);
            if (context.EmitRegisterRun)
                return;

            il.Emit(OpCodes.Ldloc, source);
            il.Emit(signed ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, GetMultiplyCoreCyclesMethod);
            il.Emit(OpCodes.Ldc_I4, GetEaOperandCyclesForTiming(instruction.Source, M68kOperandSize.Word));
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, cycles);
            context.EmitAddCycles(cycles);
        }

        private static void EmitV2Divide(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label exit,
            bool signed)
        {
            var divisor = context.PipelineDivideOperand ?? il.DeclareLocal(typeof(uint));
            var dividend = il.DeclareLocal(typeof(uint));
            var value = il.DeclareLocal(typeof(uint));
            var packed = il.DeclareLocal(typeof(ulong));
            var cycles = il.DeclareLocal(typeof(int));
            context.EmitMaterializePendingFlags();
            if (!context.PreserveM68000Pipeline)
            {
                var nonZero = il.DefineLabel();
                EmitV2LoadSourceValue(il, context, instruction.Source, M68kOperandSize.Word);
                il.Emit(OpCodes.Conv_U2);
                il.Emit(OpCodes.Stloc, divisor);
                il.Emit(OpCodes.Ldloc, divisor);
                il.Emit(OpCodes.Brtrue, nonZero);

                context.EmitStoreState(recordLazyWriteback: false);
                context.EmitBeginCoreInstructionCycleFloor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, ExecuteV2DivideByZeroMethod);
                context.EmitReloadState();
                il.Emit(OpCodes.Br, exit);
                il.MarkLabel(nonZero);
            }

            context.EmitLoadDataRegister(instruction.Register, M68kOperandSize.Long);
            il.Emit(OpCodes.Stloc, dividend);
            il.Emit(OpCodes.Ldloc, dividend);
            il.Emit(OpCodes.Ldloc, divisor);
            il.Emit(OpCodes.Ldloc, context.StatusRegister);
            il.Emit(signed ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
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
            if (context.PreserveM68000Pipeline)
                il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, dividend);
            il.Emit(OpCodes.Ldloc, divisor);
            il.Emit(signed ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, context.PreserveM68000Pipeline
                ? GetCachedDivideCoreCyclesMethod
                : GetDivideCoreCyclesMethod);
            il.Emit(OpCodes.Ldc_I4, GetEaOperandCyclesForTiming(instruction.Source, M68kOperandSize.Word));
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, cycles);
            context.EmitAddCycles(cycles);
        }

        private static void EmitV2Bra(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label[] labels,
            Dictionary<uint, int> addressToIndex,
            Label exit,
            uint root,
            uint codeStart,
            int byteLength,
            bool recordOutOfBlockSideExit)
        {
            var target = GetBranchTarget(instruction);
            context.EmitAddCycles(10);
            context.EmitSetProgramCounter(target);
            if (context.PreserveM68000Pipeline)
                context.EmitRetireM68000PipelineInstruction(shortBranch: true);
            EmitV2BranchToTarget(
                il,
                context,
                target,
                labels,
                addressToIndex,
                exit,
                root,
                codeStart,
                byteLength,
                isFallthrough: false,
                recordOutOfBlockSideExit);
        }

        private static void EmitV2Jmp(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label exit,
            uint root,
            uint codeStart,
            int byteLength,
            bool recordOutOfBlockSideExit)
        {
            var target = il.DeclareLocal(typeof(uint));
            EmitV2ResolveAddress(il, context, instruction.Source);
            il.Emit(OpCodes.Stloc, target);
            il.Emit(OpCodes.Ldloc, target);
            il.Emit(OpCodes.Stloc, context.ProgramCounter);
            context.EmitAddCycles(GetJmpCyclesForTiming(instruction.Source));
            if (recordOutOfBlockSideExit ||
                instruction.Source.Kind is not (M68kJitEaKind.AbsoluteWord or M68kJitEaKind.AbsoluteLong))
            {
                context.EmitRecordOutOfBlockSideExit(root, target, codeStart, byteLength, isFallthrough: false);
            }
            else
            {
                context.EmitMarkOutOfBlockBranchExit(root, target, codeStart, byteLength, isFallthrough: false);
            }

            il.Emit(OpCodes.Br, exit);
        }

        private static void EmitV2Jsr(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label exit,
            uint root,
            uint codeStart,
            int byteLength)
        {
            var target = il.DeclareLocal(typeof(uint));
            var jumped = il.DefineLabel();
            EmitV2ResolveAddress(il, context, instruction.Source);
            il.Emit(OpCodes.Stloc, target);
            context.EmitStoreState(recordLazyWriteback: false);
            context.EmitBeginCoreInstructionCycleFloor();
            LocalBuilder? completed = null;
            if (context.ReportM68040MemoryFaults)
            {
                completed = il.DeclareLocal(typeof(bool));
                il.BeginExceptionBlock();
            }
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, target);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldc_I4, GetV2JsrCycles(instruction));
            il.Emit(instruction.Source.Kind == M68kJitEaKind.AbsoluteLong ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, ExecuteCompiledJumpToMethod);
            if (completed != null)
            {
                il.Emit(OpCodes.Stloc, completed);
                EmitV2MemoryFaultWriteback(il, context, flushState: false);
                il.Emit(OpCodes.Ldloc, completed);
            }
            il.Emit(OpCodes.Brtrue, jumped);
            il.Emit(OpCodes.Ldloc, context.Executed);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stloc, context.Executed);
            context.EmitReloadState();
            il.Emit(OpCodes.Br, exit);

            il.MarkLabel(jumped);
            context.EmitReloadState();
            context.EmitRecordOutOfBlockSideExit(root, target, codeStart, byteLength, isFallthrough: false);
            il.Emit(OpCodes.Br, exit);
        }

        private static void EmitV2Bsr(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label[] labels,
            Dictionary<uint, int> addressToIndex,
            Label exit,
            uint root,
            uint codeStart,
            int byteLength)
        {
            var target = GetBranchTarget(instruction);
            if (context.M68000MemoryHelpers && context.CallGraphReturns is { Length: > 0 } &&
                addressToIndex.TryGetValue(target, out var callIndex))
            {
                var timedStack = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                context.EmitLoadAddressRegister(7);
                il.Emit(OpCodes.Ldloc, context.ProgramCounter);
                EmitLoadUIntConstant(il, codeStart);
                il.Emit(OpCodes.Ldc_I4, byteLength);
                il.Emit(OpCodes.Call, TryPushM68000ZeroWaitReturnMethod);
                il.Emit(OpCodes.Brfalse, timedStack);
                EmitV2AdjustCallStack(il, context, pushing: true);
                context.EmitSetProgramCounter(target);
                context.EmitAddCycles(18);
                il.Emit(OpCodes.Br, labels[callIndex]);
                il.MarkLabel(timedStack);
            }

            var stackResolved = il.DefineLabel();
            if (context.GuardCodeWrites)
            {
                var timedStack = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                context.EmitLoadAddressRegister(7);
                il.Emit(OpCodes.Ldloc, context.ProgramCounter);
                il.Emit(OpCodes.Call, TryPushZeroWaitReturnMethod);
                il.Emit(OpCodes.Brfalse, timedStack);
                EmitV2AdjustCallStack(il, context, pushing: true);
                il.Emit(OpCodes.Br, stackResolved);
                il.MarkLabel(timedStack);
            }

            context.EmitStoreState(recordLazyWriteback: false);
            if (context.ReportM68040MemoryFaults)
                il.BeginExceptionBlock();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, context.ProgramCounter);
            EmitLoadUIntConstant(il, target);
            il.Emit(OpCodes.Call, PushBranchReturnAddressMethod);
            if (context.ReportM68040MemoryFaults)
                EmitV2MemoryFaultWriteback(il, context, flushState: false);
            context.EmitReloadState();
            il.MarkLabel(stackResolved);
            context.EmitSetProgramCounter(target);
            context.EmitAddCycles(18);
            if (!context.M68000MemoryHelpers && context.CallGraphReturns != null &&
                addressToIndex.TryGetValue(target, out var targetIndex))
            {
                il.Emit(OpCodes.Br, labels[targetIndex]);
                return;
            }

            if (context.GuardCodeWrites)
            {
                var regularBranch = il.DefineLabel();
                context.EmitCanContinue(regularBranch);
                var returnTarget = il.DeclareLocal(typeof(uint));
                il.Emit(OpCodes.Ldarg_0);
                EmitLoadUIntConstant(il, target);
                context.EmitLoadAddressRegister(7);
                il.Emit(OpCodes.Ldloca_S, returnTarget);
                il.Emit(OpCodes.Call, TryReadUncachedLeafReturnMethod);
                il.Emit(OpCodes.Brfalse, regularBranch);

                context.EmitStartInstruction(target, 0x4E75, 2);
                EmitV2AdjustCallStack(il, context, pushing: false);
                context.EmitSetProgramCounter(returnTarget);
                context.EmitAddCycles(16);

                var returnAddress = GetInstructionFallthrough(instruction);
                if (addressToIndex.TryGetValue(returnAddress, out var returnIndex))
                {
                    il.Emit(OpCodes.Ldloc, returnTarget);
                    EmitLoadUIntConstant(il, returnAddress);
                    il.Emit(OpCodes.Beq, labels[returnIndex]);
                }

                context.EmitMarkOutOfBlockBranchExit(root, returnTarget, codeStart, byteLength, isFallthrough: false);
                il.Emit(OpCodes.Br, exit);
                il.MarkLabel(regularBranch);
                context.EmitMarkOutOfBlockBranchExit(root, target, codeStart, byteLength, isFallthrough: false);
            }
            else
            {
                context.EmitRecordOutOfBlockSideExit(root, target, codeStart, byteLength, isFallthrough: false);
            }
            il.Emit(OpCodes.Br, exit);
        }

        private static bool IsM68000CallGraph(M68kDecodedInstruction[] instructions)
        {
            var hasCall = false;
            foreach (var instruction in instructions)
            {
                if (instruction.Operation == M68kJitOperation.Bsr)
                    hasCall = true;
                else if (instruction.Operation != M68kJitOperation.Rts && !IsPureCpuInstruction(instruction))
                    return false;
            }

            // Only the guarded stack operations may touch memory inside the graph.
            return hasCall && !RequiresPipelineAwareM68000Delegate(instructions, pureCpuBatchEligible: true);
        }

        private static int GetV2JsrCycles(M68kDecodedInstruction instruction)
            => instruction.Source.Kind == M68kJitEaKind.AddressIndirect ? 16 : 18;

        private static void EmitV2Rts(
            ILGenerator il,
            V2EmitContext context,
            Label[] labels,
            Dictionary<uint, int> addressToIndex,
            Label exit,
            uint root,
            uint codeStart,
            int byteLength)
        {
            var target = il.DeclareLocal(typeof(uint));
            if (context.M68000MemoryHelpers && context.CallGraphReturns is { Length: > 0 })
            {
                var timedStack = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                context.EmitLoadAddressRegister(7);
                il.Emit(OpCodes.Ldloca_S, target);
                il.Emit(OpCodes.Call, TryPullM68000ZeroWaitReturnMethod);
                il.Emit(OpCodes.Brfalse, timedStack);
                EmitV2AdjustCallStack(il, context, pushing: false);
                context.EmitSetProgramCounter(target);
                context.EmitAddCycles(16);
                EmitV2CallGraphReturnTargets(il, context.CallGraphReturns, target, labels, addressToIndex);
                context.EmitRecordOutOfBlockSideExit(root, target, codeStart, byteLength, isFallthrough: false);
                il.Emit(OpCodes.Br, exit);
                il.MarkLabel(timedStack);
            }

            var stackResolved = il.DefineLabel();
            if (context.GuardCodeWrites)
            {
                var timedStack = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                context.EmitLoadAddressRegister(7);
                il.Emit(OpCodes.Ldloca_S, target);
                il.Emit(OpCodes.Call, TryPullZeroWaitReturnMethod);
                il.Emit(OpCodes.Brfalse, timedStack);
                EmitV2AdjustCallStack(il, context, pushing: false);
                il.Emit(OpCodes.Br, stackResolved);
                il.MarkLabel(timedStack);
            }

            context.EmitStoreState(recordLazyWriteback: false);
            if (context.ReportM68040MemoryFaults)
                il.BeginExceptionBlock();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, PullLongMethod);
            il.Emit(OpCodes.Stloc, target);
            if (context.ReportM68040MemoryFaults)
                EmitV2MemoryFaultWriteback(il, context, flushState: false);
            context.EmitReloadState();
            il.MarkLabel(stackResolved);
            context.EmitSetProgramCounter(target);
            context.EmitAddCycles(16);
            if (!context.M68000MemoryHelpers && context.CallGraphReturns is { Length: > 0 } returnAddresses)
            {
                EmitV2CallGraphReturnTargets(il, returnAddresses, target, labels, addressToIndex);
            }

            if (context.GuardCodeWrites)
                context.EmitMarkOutOfBlockBranchExit(root, target, codeStart, byteLength, isFallthrough: false);
            else
                context.EmitRecordOutOfBlockSideExit(root, target, codeStart, byteLength, isFallthrough: false);
            il.Emit(OpCodes.Br, exit);
        }

        private static void EmitV2CallGraphReturnTargets(
            ILGenerator il, uint[] addresses, LocalBuilder target, Label[] labels, Dictionary<uint, int> addressToIndex)
        {
            foreach (var address in addresses)
            {
                il.Emit(OpCodes.Ldloc, target);
                EmitLoadUIntConstant(il, address);
                il.Emit(OpCodes.Beq, labels[addressToIndex[address]]);
            }
        }

        private static void EmitV2AdjustCallStack(ILGenerator il, V2EmitContext context, bool pushing)
        {
            var stackPointer = il.DeclareLocal(typeof(uint));
            context.EmitLoadAddressRegister(7);
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(pushing ? OpCodes.Sub : OpCodes.Add);
            il.Emit(OpCodes.Stloc, stackPointer);
            context.EmitStoreAddressRegister(7, stackPointer);
        }

        private static void EmitV2Bcc(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label[] labels,
            Dictionary<uint, int> addressToIndex,
            Label exit,
            uint root,
            uint codeStart,
            int byteLength,
            bool recordOutOfBlockSideExit)
        {
            var notTaken = il.DefineLabel();
            var target = GetBranchTarget(instruction);
            context.EmitCheckCondition(instruction.Condition);
            il.Emit(OpCodes.Brfalse, notTaken);
            context.EmitAddCycles(10);
            context.EmitSetProgramCounter(target);
            EmitV2BranchToTarget(
                il,
                context,
                target,
                labels,
                addressToIndex,
                exit,
                root,
                codeStart,
                byteLength,
                isFallthrough: false,
                recordOutOfBlockSideExit);
            il.MarkLabel(notTaken);
            context.EmitAddCycles(8);
        }

        private static void EmitV2Dbcc(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label[] labels,
            Dictionary<uint, int> addressToIndex,
            Label exit,
            uint root,
            uint codeStart,
            int byteLength,
            bool recordOutOfBlockSideExit)
        {
            var conditionFalse = il.DefineLabel();
            var expired = il.DefineLabel();
            var done = il.DefineLabel();
            var target = GetBranchTarget(instruction);
            context.EmitCheckCondition(instruction.Condition);
            il.Emit(OpCodes.Brfalse, conditionFalse);
            context.EmitAddCycles(12);
            il.Emit(OpCodes.Br, done);

            il.MarkLabel(conditionFalse);
            EmitV2DecrementBranchCounter(il, context, instruction.Register, expired);
            context.EmitAddCycles(10);
            context.EmitSetProgramCounter(target);
            EmitV2BranchToTarget(
                il,
                context,
                target,
                labels,
                addressToIndex,
                exit,
                root,
                codeStart,
                byteLength,
                isFallthrough: false,
                recordOutOfBlockSideExit);

            il.MarkLabel(expired);
            context.EmitAddCycles(14);
            il.MarkLabel(done);
        }

        private static void EmitV2DecrementBranchCounter(
            ILGenerator il, V2EmitContext context, int register, Label expired)
        {
            var counter = il.DeclareLocal(typeof(uint));
            context.EmitLoadDataRegister(register, M68kOperandSize.Word);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Conv_U2);
            il.Emit(OpCodes.Stloc, counter);
            context.EmitStoreDataRegister(register, counter, M68kOperandSize.Word);
            il.Emit(OpCodes.Ldloc, counter);
            EmitLoadUIntConstant(il, 0xFFFF);
            il.Emit(OpCodes.Beq, expired);
        }

        private static void EmitV2BranchToTarget(
            ILGenerator il,
            V2EmitContext context,
            uint target,
            Label[] labels,
            Dictionary<uint, int> addressToIndex,
            Label exit,
            uint root,
            uint codeStart,
            int byteLength,
            bool isFallthrough,
            bool recordOutOfBlockSideExit)
        {
            if (addressToIndex.TryGetValue(target, out var targetIndex))
            {
                il.Emit(OpCodes.Br, labels[targetIndex]);
                return;
            }

            if (recordOutOfBlockSideExit)
            {
                context.EmitRecordOutOfBlockSideExit(root, target, codeStart, byteLength, isFallthrough);
            }
            else
            {
                context.EmitMarkOutOfBlockBranchExit(root, target, codeStart, byteLength, isFallthrough);
            }

            il.Emit(OpCodes.Br, exit);
        }

        private static void EmitV2SequentialSuccessor(
            ILGenerator il,
            M68kDecodedInstruction instruction,
            int instructionIndex,
            M68kDecodedInstruction[] instructions,
            Label[] labels,
            Dictionary<uint, int> addressToIndex,
            Label exit)
        {
            var successor = Normalize(instruction.ProgramCounter + (uint)instruction.Length);
            if (instructionIndex + 1 < instructions.Length &&
                instructions[instructionIndex + 1].ProgramCounter == successor)
            {
                return;
            }

            if (addressToIndex.TryGetValue(successor, out var successorIndex))
            {
                il.Emit(OpCodes.Br, labels[successorIndex]);
                return;
            }

            il.Emit(OpCodes.Br, exit);
        }

        private static void EmitV2LoadSourceValue(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedEa source,
            M68kOperandSize size)
        {
            switch (source.Kind)
            {
                case M68kJitEaKind.DataRegister:
                    context.EmitLoadDataRegister(source.Register, size);
                    return;
                case M68kJitEaKind.AddressRegister:
                    context.EmitLoadAddressRegister(source.Register);
                    if (size == M68kOperandSize.Word)
                    {
                        EmitLoadUIntConstant(il, 0xFFFF);
                        il.Emit(OpCodes.And);
                    }

                    return;
                case M68kJitEaKind.Immediate:
                    EmitLoadUIntConstant(il, source.Immediate & M68kCpuState.Mask(size));
                    return;
                default:
                    if (!IsV2MemoryReadEa(source))
                    {
                        throw new InvalidOperationException("The v2 JIT attempted to load an unsupported source operand.");
                    }

                    EmitV2ReadMemoryOperand(il, context, source, size);
                    return;
            }
        }

        private static LocalBuilder EmitV2ReadMemoryOperand(
            ILGenerator il, V2EmitContext context, M68kDecodedEa ea, M68kOperandSize size)
        {
            var address = il.DeclareLocal(typeof(uint));
            bool deferPostincrement = context.DeferOperandReadAddressUpdates && ea.Kind == M68kJitEaKind.AddressPostincrement;
            bool deferPredecrement = context.DeferOperandReadAddressUpdates &&
                ea.Kind == M68kJitEaKind.AddressPredecrement && size == M68kOperandSize.Long;
            if (deferPostincrement || deferPredecrement)
            {
                context.EmitLoadAddressRegister(ea.Register);
                if (deferPredecrement)
                {
                    EmitLoadUIntConstant(il, AddressIncrement(ea.Register, size));
                    il.Emit(OpCodes.Sub);
                }
            }
            else
                EmitV2ResolveMemoryReadAddress(il, context, ea, size);

            il.Emit(OpCodes.Stloc, address);
            EmitV2ReadMemoryValueFromAddress(il, context, address, size);
            if (deferPostincrement)
                EmitV2CommitPostincrement(il, context, ea, size, address);
            else if (deferPredecrement)
                context.EmitStoreAddressRegister(ea.Register, address);
            return address;
        }

        private static void EmitV2CommitPostincrement(
            ILGenerator il, V2EmitContext context, M68kDecodedEa ea, M68kOperandSize size, LocalBuilder address)
        {
            var updated = il.DeclareLocal(typeof(uint));
            il.Emit(OpCodes.Ldloc, address);
            EmitLoadUIntConstant(il, AddressIncrement(ea.Register, size));
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, updated);
            context.EmitStoreAddressRegister(ea.Register, updated);
        }

        private static void EmitM68040LongwordAlignmentGuard(
            ILGenerator il, V2EmitContext context, LocalBuilder address, M68kOperandSize size, Label slowPath)
        {
            if (!context.UseM68020BriefIndexedAddressing || size != M68kOperandSize.Long)
                return;

            il.Emit(OpCodes.Ldloc, address);
            il.Emit(OpCodes.Ldc_I4_3);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brtrue, slowPath);
        }

        private static void EmitV2ReadMemoryValueFromAddress(
            ILGenerator il,
            V2EmitContext context,
            LocalBuilder address,
            M68kOperandSize size)
        {
            var slowRead = il.DefineLabel();
            var done = il.DefineLabel();
            if (context.ZeroWaitProbeEnabled)
            {
                context.EmitBranchToSlowForM68040Translation(address, write: false, slowRead);
                EmitM68040LongwordAlignmentGuard(il, context, address, size, slowRead);
                if (context.M68040DirectRamEnabled)
                {
                    var directValue = il.DeclareLocal(typeof(uint));
                    var directMiss = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloca_S, context.Cycles);
                    il.Emit(OpCodes.Ldloc, address);
                    il.Emit(OpCodes.Ldloca_S, directValue);
                    il.Emit(OpCodes.Call, GetM68040DirectReadMethod(size));
                    il.Emit(OpCodes.Brfalse, directMiss);
                    il.Emit(OpCodes.Ldloc, directValue);
                    il.Emit(OpCodes.Br, done);
                    il.MarkLabel(directMiss);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloca_S, context.Cycles);
                    il.Emit(OpCodes.Call, FlushM68040DirectRamWorkRefMethod);
                }

                if (context.M68000MemoryHelpers)
                {
                    var directOffset = il.DeclareLocal(typeof(int));
                    var directRead = il.DefineLabel();
                    var dynamicProbe = il.DefineLabel();
                    EmitSelectV2M68000DirectZeroWaitMemory(
                        il,
                        context,
                        address,
                        GetV2MemoryByteCount(size),
                        directOffset,
                        directRead,
                        dynamicProbe);
                    il.MarkLabel(directRead);
                    EmitLoadV2ZeroWaitMemoryValue(
                        il,
                        context.M68000DirectZeroWaitMemory,
                        directOffset,
                        size);
                    context.EmitIncrementZeroWaitReadRealFast();
                    il.Emit(OpCodes.Br, done);
                    il.MarkLabel(dynamicProbe);
                }

                if (IsV2InlineZeroWaitMemoryEnabled())
                {
                    var fastMemory = il.DeclareLocal(typeof(byte[]));
                    var fastOffset = il.DeclareLocal(typeof(int));
                    var fastTarget = il.DeclareLocal(typeof(M68kJitMemoryKind));
                    var fastMemoryBus = il.DeclareLocal(typeof(IM68kJitFastMemoryBus));
                    var fastRead = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, FastMemoryBusField);
                    il.Emit(OpCodes.Stloc, fastMemoryBus);
                    il.Emit(OpCodes.Ldloc, fastMemoryBus);
                    il.Emit(OpCodes.Brfalse, slowRead);
                    EmitSelectV2InlineZeroWaitMemory(
                        il,
                        fastMemoryBus,
                        address,
                        GetV2MemoryByteCount(size),
                        fastMemory,
                        fastOffset,
                        fastTarget,
                        allowRom: true,
                        normalize24Bit: context.M68000MemoryHelpers,
                        fastRead,
                        slowRead);
                    il.MarkLabel(fastRead);
                    EmitLoadV2ZeroWaitMemoryValue(il, fastMemory, fastOffset, size);
                    context.EmitIncrementZeroWaitRead(fastTarget);
                    il.Emit(OpCodes.Br, done);
                }
                else
                {
                    var fastValue = il.DeclareLocal(typeof(uint));
                    var fastMemoryBus = il.DeclareLocal(typeof(IM68kJitFastMemoryBus));
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, FastMemoryBusField);
                    il.Emit(OpCodes.Stloc, fastMemoryBus);
                    il.Emit(OpCodes.Ldloc, fastMemoryBus);
                    il.Emit(OpCodes.Brfalse, slowRead);
                    il.Emit(OpCodes.Ldloc, fastMemoryBus);
                    il.Emit(OpCodes.Ldloc, address);
                    il.Emit(OpCodes.Ldc_I4, (int)size);
                    il.Emit(OpCodes.Ldloca_S, fastValue);
                    il.Emit(OpCodes.Callvirt, TryReadJitZeroWaitMemoryMethod);
                    il.Emit(OpCodes.Brfalse, slowRead);
                    il.Emit(OpCodes.Ldloc, fastValue);
                    il.Emit(OpCodes.Br, done);
                }
            }

            il.MarkLabel(slowRead);
            if (context.M68040DirectRamEnabled)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloca_S, context.Cycles);
                il.Emit(OpCodes.Call, FlushM68040DirectRamWorkRefMethod);
            }

            if (context.FastReadOnlyFailureEnabled)
            {
                il.Emit(OpCodes.Br, context.FastReadOnlyFailureLabel);
                il.MarkLabel(done);
                return;
            }

            if (context.ZeroWaitProbeEnabled)
            {
                context.EmitIncrementZeroWaitSlowRead();
            }

            context.EmitStoreInstructionContext();
            LocalBuilder? faultableValue = null;
            if (context.ReportM68040MemoryFaults)
            {
                faultableValue = il.DeclareLocal(typeof(uint));
                il.BeginExceptionBlock();
            }
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloca_S, context.Cycles);
            il.Emit(OpCodes.Ldloc, address);
            if (context.M68000MemoryHelpers)
            {
                il.Emit(OpCodes.Call, GetM68000V2ReadMemorySlowRefMethod(size));
            }
            else
            {
                il.Emit(OpCodes.Ldc_I4, (int)size);
                il.Emit(OpCodes.Call, ReadMemoryValueForV2BatchSlowRefMethod);
            }
            if (faultableValue != null)
            {
                il.Emit(OpCodes.Stloc, faultableValue);
                EmitV2MemoryFaultWriteback(il, context);
                il.Emit(OpCodes.Ldloc, faultableValue);
            }
            il.MarkLabel(done);
        }

        private static void EmitV2StoreMemoryValue(
            ILGenerator il,
            V2EmitContext context,
            LocalBuilder address,
            LocalBuilder value,
            M68kOperandSize size,
            int m68000PreWriteCycles = 0)
        {
            var slowWrite = il.DefineLabel();
            var done = il.DefineLabel();
            if (context.ZeroWaitProbeEnabled)
            {
                context.EmitBranchToSlowForM68040Translation(address, write: true, slowWrite);
                EmitM68040LongwordAlignmentGuard(il, context, address, size, slowWrite);
                if (context.M68040DirectRamEnabled)
                {
                    var directMiss = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloca_S, context.Cycles);
                    il.Emit(OpCodes.Ldloc, address);
                    il.Emit(OpCodes.Ldloc, value);
                    il.Emit(OpCodes.Call, GetM68040DirectWriteMethod(size));
                    il.Emit(OpCodes.Brfalse, directMiss);
                    il.Emit(OpCodes.Br, done);
                    il.MarkLabel(directMiss);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldloca_S, context.Cycles);
                    il.Emit(OpCodes.Call, FlushM68040DirectRamWorkRefMethod);
                }

                if (context.M68000MemoryHelpers)
                {
                    var directOffset = il.DeclareLocal(typeof(int));
                    var normalizedAddress = il.DeclareLocal(typeof(uint));
                    var directWrite = il.DefineLabel();
                    var dynamicProbe = il.DefineLabel();
                    EmitSelectV2M68000DirectZeroWaitMemory(
                        il,
                        context,
                        address,
                        GetV2MemoryByteCount(size),
                        directOffset,
                        directWrite,
                        dynamicProbe,
                        normalizedAddress);
                    il.MarkLabel(directWrite);
                    EmitStoreV2ZeroWaitMemoryValue(
                        il,
                        context.M68000DirectZeroWaitMemory,
                        directOffset,
                        value,
                        size);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, DirectRamBusField);
                    il.Emit(OpCodes.Ldloc, normalizedAddress);
                    il.Emit(OpCodes.Ldc_I4, GetV2MemoryByteCount(size));
                    il.Emit(OpCodes.Callvirt, CompleteJitDirectRamWriteMethod);
                    context.EmitIncrementZeroWaitWriteRealFast();
                    il.Emit(OpCodes.Br, done);
                    il.MarkLabel(dynamicProbe);
                }

                if (IsV2InlineZeroWaitMemoryEnabled())
                {
                    var fastMemory = il.DeclareLocal(typeof(byte[]));
                    var fastOffset = il.DeclareLocal(typeof(int));
                    var fastTarget = il.DeclareLocal(typeof(M68kJitMemoryKind));
                    var fastMemoryBus = il.DeclareLocal(typeof(IM68kJitFastMemoryBus));
                    var fastWrite = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, FastMemoryBusField);
                    il.Emit(OpCodes.Stloc, fastMemoryBus);
                    il.Emit(OpCodes.Ldloc, fastMemoryBus);
                    il.Emit(OpCodes.Brfalse, slowWrite);
                    EmitSelectV2InlineZeroWaitMemory(
                        il,
                        fastMemoryBus,
                        address,
                        GetV2MemoryByteCount(size),
                        fastMemory,
                        fastOffset,
                        fastTarget,
                        allowRom: false,
                        normalize24Bit: context.M68000MemoryHelpers,
                        fastWrite,
                        slowWrite);
                    il.MarkLabel(fastWrite);
                    EmitStoreV2ZeroWaitMemoryValue(il, fastMemory, fastOffset, value, size);
                    il.Emit(OpCodes.Ldloc, fastMemoryBus);
                    il.Emit(OpCodes.Ldloc, address);
                    il.Emit(OpCodes.Ldc_I4, GetV2MemoryByteCount(size));
                    il.Emit(OpCodes.Callvirt, CompleteJitZeroWaitWriteMethod);
                    context.EmitIncrementZeroWaitWriteRealFast();
                    il.Emit(OpCodes.Br, done);
                }
                else
                {
                    var fastMemoryBus = il.DeclareLocal(typeof(IM68kJitFastMemoryBus));
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, FastMemoryBusField);
                    il.Emit(OpCodes.Stloc, fastMemoryBus);
                    il.Emit(OpCodes.Ldloc, fastMemoryBus);
                    il.Emit(OpCodes.Brfalse, slowWrite);
                    il.Emit(OpCodes.Ldloc, fastMemoryBus);
                    il.Emit(OpCodes.Ldloc, address);
                    il.Emit(OpCodes.Ldloc, value);
                    il.Emit(OpCodes.Ldc_I4, (int)size);
                    il.Emit(OpCodes.Callvirt, TryWriteJitZeroWaitMemoryMethod);
                    il.Emit(OpCodes.Brtrue, done);
                }
            }

            il.MarkLabel(slowWrite);
            if (context.M68040DirectRamEnabled)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldloca_S, context.Cycles);
                il.Emit(OpCodes.Call, FlushM68040DirectRamWorkRefMethod);
            }

            if (context.ZeroWaitProbeEnabled)
            {
                context.EmitIncrementZeroWaitSlowWrite();
            }

            if (context.M68000MemoryHelpers && m68000PreWriteCycles != 0)
            {
                context.EmitAddCycles(m68000PreWriteCycles);
            }

            context.EmitStoreInstructionContext();
            if (context.ReportM68040MemoryFaults)
                il.BeginExceptionBlock();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloca_S, context.Cycles);
            il.Emit(OpCodes.Ldloc, address);
            il.Emit(OpCodes.Ldloc, value);
            if (context.M68000MemoryHelpers)
            {
                il.Emit(OpCodes.Call, GetM68000V2WriteMemorySlowRefMethod(size));
            }
            else
            {
                il.Emit(OpCodes.Ldc_I4, (int)size);
                il.Emit(OpCodes.Call, WriteMemoryValueForV2BatchSlowRefMethod);
            }
            if (context.ReportM68040MemoryFaults)
                EmitV2MemoryFaultWriteback(il, context);
            if (context.M68000MemoryHelpers)
            {
                context.EmitMarkM68000SlowWrite();
            }
            il.MarkLabel(done);
        }

        private static void EmitV2MemoryFaultWriteback(ILGenerator il, V2EmitContext context, bool flushState = true)
        {
            il.BeginCatchBlock(typeof(M68040MmuFaultException));
            // The v2 emitter counts the current instruction when it enters it.
            il.Emit(OpCodes.Ldloc, context.Executed);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Call, SetCompiledInstructionsBeforeFaultMethod);
            if (flushState)
                context.EmitStoreState(recordLazyWriteback: false);
            il.Emit(OpCodes.Rethrow);
            il.EndExceptionBlock();
        }

        private static int GetV2MemoryByteCount(M68kOperandSize size)
        {
            return size == M68kOperandSize.Long ? 4 : size == M68kOperandSize.Word ? 2 : 1;
        }

        private static MethodInfo GetM68040DirectReadMethod(M68kOperandSize size)
            => size switch
            {
                M68kOperandSize.Byte => TryReadM68040DirectRamByteMethod,
                M68kOperandSize.Word => TryReadM68040DirectRamWordMethod,
                _ => TryReadM68040DirectRamLongMethod
            };

        private static MethodInfo GetM68040DirectWriteMethod(M68kOperandSize size)
            => size switch
            {
                M68kOperandSize.Byte => TryWriteM68040DirectRamByteMethod,
                M68kOperandSize.Word => TryWriteM68040DirectRamWordMethod,
                _ => TryWriteM68040DirectRamLongMethod
            };

        private static MethodInfo GetM68000V2ReadMemorySlowRefMethod(M68kOperandSize size)
            => size switch
            {
                M68kOperandSize.Byte => ReadM68000MemoryValueForV2BatchSlowRefByteMethod,
                M68kOperandSize.Word => ReadM68000MemoryValueForV2BatchSlowRefWordMethod,
                _ => ReadM68000MemoryValueForV2BatchSlowRefLongMethod
            };

        private static MethodInfo GetM68000V2WriteMemorySlowRefMethod(M68kOperandSize size)
            => size switch
            {
                M68kOperandSize.Byte => WriteM68000MemoryValueForV2BatchSlowRefByteMethod,
                M68kOperandSize.Word => WriteM68000MemoryValueForV2BatchSlowRefWordMethod,
                _ => WriteM68000MemoryValueForV2BatchSlowRefLongMethod
            };

        private static void EmitSelectV2M68000DirectZeroWaitMemory(
            ILGenerator il,
            V2EmitContext context,
            LocalBuilder address,
            int byteCount,
            LocalBuilder offset,
            Label success,
            Label fail,
            LocalBuilder? normalizedAddress = null)
        {
            normalizedAddress ??= il.DeclareLocal(typeof(uint));
            var bank = il.DeclareLocal(typeof(int));
            var inBank = il.DeclareLocal(typeof(int));

            il.Emit(OpCodes.Ldloc, context.M68000DirectZeroWaitBankShift);
            il.Emit(OpCodes.Brfalse, fail);
            il.Emit(OpCodes.Ldloc, address);
            EmitLoadUIntConstant(il, 0x00FF_FFFF);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, normalizedAddress);
            if (byteCount != 1)
            {
                il.Emit(OpCodes.Ldloc, normalizedAddress);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Brtrue, fail);
            }

            il.Emit(OpCodes.Ldloc, normalizedAddress);
            il.Emit(OpCodes.Ldloc, context.M68000DirectZeroWaitBankMask);
            il.Emit(OpCodes.Conv_U4);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, inBank);
            il.Emit(OpCodes.Ldloc, inBank);
            il.Emit(OpCodes.Ldloc, context.M68000DirectZeroWaitBankMask);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldc_I4, byteCount);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Bgt_Un, fail);

            il.Emit(OpCodes.Ldloc, normalizedAddress);
            il.Emit(OpCodes.Ldloc, context.M68000DirectZeroWaitBankShift);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stloc, bank);
            il.Emit(OpCodes.Ldloc, bank);
            il.Emit(OpCodes.Conv_U8);
            il.Emit(OpCodes.Ldloc, context.M68000DirectZeroWaitBankKinds);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_U8);
            il.Emit(OpCodes.Bge_Un, fail);
            il.Emit(OpCodes.Ldloc, context.M68000DirectZeroWaitBankKinds);
            il.Emit(OpCodes.Ldloc, bank);
            il.Emit(OpCodes.Ldelem_U1);
            il.Emit(OpCodes.Ldc_I4, (int)M68kJitDirectRamBankKind.RealFast);
            il.Emit(OpCodes.Bne_Un, fail);

            il.Emit(OpCodes.Ldloc, context.M68000DirectZeroWaitBankOffsets);
            il.Emit(OpCodes.Ldloc, bank);
            il.Emit(OpCodes.Ldelem_I4);
            il.Emit(OpCodes.Ldloc, inBank);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, offset);
            EmitBranchIfV2InlineMemoryRangeTooSmall(
                il,
                context.M68000DirectZeroWaitMemory,
                offset,
                byteCount,
                fail);
            il.Emit(OpCodes.Br, success);
        }

        private static void EmitSelectV2InlineZeroWaitMemory(
            ILGenerator il,
            LocalBuilder fastMemoryBus,
            LocalBuilder address,
            int byteCount,
            LocalBuilder memory,
            LocalBuilder offset,
            LocalBuilder targetKind,
            bool allowRom,
            bool normalize24Bit,
            Label success,
            Label fail)
        {
            var normalizedAddress = il.DeclareLocal(typeof(uint));
            il.Emit(OpCodes.Ldloc, address);
            if (normalize24Bit)
            {
                EmitLoadUIntConstant(il, 0x00FF_FFFF);
                il.Emit(OpCodes.And);
            }
            il.Emit(OpCodes.Stloc, normalizedAddress);
            if (byteCount != 1)
            {
                il.Emit(OpCodes.Ldloc, normalizedAddress);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.And);
                il.Emit(OpCodes.Brtrue, fail);
            }

            il.Emit(OpCodes.Ldloc, fastMemoryBus);
            il.Emit(OpCodes.Ldloc, normalizedAddress);
            il.Emit(OpCodes.Ldc_I4, byteCount);
            il.Emit(OpCodes.Ldloca, memory);
            il.Emit(OpCodes.Ldloca, offset);
            il.Emit(OpCodes.Ldloca, targetKind);
            il.Emit(OpCodes.Callvirt, allowRom ? TryGetJitZeroWaitReadMemoryMethod : TryGetJitZeroWaitWriteMemoryMethod);
            il.Emit(OpCodes.Brtrue, success);
            il.Emit(OpCodes.Br, fail);
        }

        private static void EmitBranchIfV2InlineMemoryRangeTooSmall(
            ILGenerator il,
            LocalBuilder memory,
            LocalBuilder offset,
            int byteCount,
            Label fail)
        {
            il.Emit(OpCodes.Ldloc, offset);
            il.Emit(OpCodes.Conv_U8);
            il.Emit(OpCodes.Ldc_I8, (long)byteCount);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloc, memory);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_U8);
            il.Emit(OpCodes.Bgt_Un, fail);
        }

        private static void EmitLoadV2ZeroWaitMemoryValue(
            ILGenerator il,
            LocalBuilder memory,
            LocalBuilder offset,
            M68kOperandSize size)
        {
            if (size == M68kOperandSize.Byte)
            {
                EmitLoadV2ZeroWaitMemoryByte(il, memory, offset, 0);
                il.Emit(OpCodes.Conv_U4);
                return;
            }

            EmitLoadV2ZeroWaitMemoryByte(il, memory, offset, 0);
            il.Emit(OpCodes.Ldc_I4, size == M68kOperandSize.Long ? 24 : 8);
            il.Emit(OpCodes.Shl);
            EmitLoadV2ZeroWaitMemoryByte(il, memory, offset, 1);
            if (size == M68kOperandSize.Long)
            {
                il.Emit(OpCodes.Ldc_I4, 16);
                il.Emit(OpCodes.Shl);
            }

            il.Emit(OpCodes.Or);
            if (size == M68kOperandSize.Long)
            {
                EmitLoadV2ZeroWaitMemoryByte(il, memory, offset, 2);
                il.Emit(OpCodes.Ldc_I4, 8);
                il.Emit(OpCodes.Shl);
                il.Emit(OpCodes.Or);
                EmitLoadV2ZeroWaitMemoryByte(il, memory, offset, 3);
                il.Emit(OpCodes.Or);
            }

            il.Emit(OpCodes.Conv_U4);
        }

        private static void EmitStoreV2ZeroWaitMemoryValue(
            ILGenerator il,
            LocalBuilder memory,
            LocalBuilder offset,
            LocalBuilder value,
            M68kOperandSize size)
        {
            if (size == M68kOperandSize.Byte)
            {
                EmitStoreV2ZeroWaitMemoryByte(il, memory, offset, 0, value, 0);
                return;
            }

            if (size == M68kOperandSize.Word)
            {
                EmitStoreV2ZeroWaitMemoryByte(il, memory, offset, 0, value, 8);
                EmitStoreV2ZeroWaitMemoryByte(il, memory, offset, 1, value, 0);
                return;
            }

            EmitStoreV2ZeroWaitMemoryByte(il, memory, offset, 0, value, 24);
            EmitStoreV2ZeroWaitMemoryByte(il, memory, offset, 1, value, 16);
            EmitStoreV2ZeroWaitMemoryByte(il, memory, offset, 2, value, 8);
            EmitStoreV2ZeroWaitMemoryByte(il, memory, offset, 3, value, 0);
        }

        private static void EmitLoadV2ZeroWaitMemoryByte(
            ILGenerator il,
            LocalBuilder memory,
            LocalBuilder offset,
            int displacement)
        {
            il.Emit(OpCodes.Ldloc, memory);
            EmitLoadV2ZeroWaitMemoryOffset(il, offset, displacement);
            il.Emit(OpCodes.Ldelem_U1);
        }

        private static void EmitStoreV2ZeroWaitMemoryByte(
            ILGenerator il,
            LocalBuilder memory,
            LocalBuilder offset,
            int displacement,
            LocalBuilder value,
            int shift)
        {
            il.Emit(OpCodes.Ldloc, memory);
            EmitLoadV2ZeroWaitMemoryOffset(il, offset, displacement);
            il.Emit(OpCodes.Ldloc, value);
            if (shift != 0)
            {
                il.Emit(OpCodes.Ldc_I4, shift);
                il.Emit(OpCodes.Shr_Un);
            }

            il.Emit(OpCodes.Conv_U1);
            il.Emit(OpCodes.Stelem_I1);
        }

        private static void EmitLoadV2ZeroWaitMemoryOffset(ILGenerator il, LocalBuilder offset, int displacement)
        {
            il.Emit(OpCodes.Ldloc, offset);
            if (displacement == 0)
            {
                return;
            }

            il.Emit(OpCodes.Ldc_I4, displacement);
            il.Emit(OpCodes.Add);
        }

        private static void EmitV2ResolveMemoryReadAddress(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedEa ea,
            M68kOperandSize size)
        {
            switch (ea.Kind)
            {
                case M68kJitEaKind.AddressIndirect:
                    context.EmitLoadAddressRegister(ea.Register);
                    return;
                case M68kJitEaKind.AddressPostincrement:
                {
                    var address = il.DeclareLocal(typeof(uint));
                    var updated = il.DeclareLocal(typeof(uint));
                    context.EmitLoadAddressRegister(ea.Register);
                    il.Emit(OpCodes.Stloc, address);
                    il.Emit(OpCodes.Ldloc, address);
                    EmitLoadUIntConstant(il, AddressIncrement(ea.Register, size));
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, updated);
                    context.EmitStoreAddressRegister(ea.Register, updated);
                    il.Emit(OpCodes.Ldloc, address);
                    return;
                }
                case M68kJitEaKind.AddressPredecrement:
                {
                    var address = il.DeclareLocal(typeof(uint));
                    context.EmitLoadAddressRegister(ea.Register);
                    EmitLoadUIntConstant(il, AddressIncrement(ea.Register, size));
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Stloc, address);
                    context.EmitStoreAddressRegister(ea.Register, address);
                    il.Emit(OpCodes.Ldloc, address);
                    return;
                }
                case M68kJitEaKind.AddressDisplacement:
                    context.EmitLoadAddressRegister(ea.Register);
                    il.Emit(OpCodes.Ldc_I4, (int)(short)ea.Extension0);
                    il.Emit(OpCodes.Add);
                    return;
                case M68kJitEaKind.AddressIndex:
                    context.EmitLoadAddressRegister(ea.Register);
                    EmitV2ResolveIndex(il, context, ea.Extension0);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ldc_I4, unchecked((int)(sbyte)(ea.Extension0 & 0xFF)));
                    il.Emit(OpCodes.Add);
                    return;
                case M68kJitEaKind.AbsoluteWord:
                    EmitLoadUIntConstant(il, unchecked((uint)(short)ea.Extension0));
                    return;
                case M68kJitEaKind.AbsoluteLong:
                    EmitLoadUIntConstant(il, ((uint)ea.Extension0 << 16) | ea.Extension1);
                    return;
                case M68kJitEaKind.PcDisplacement:
                    EmitLoadUIntConstant(il, unchecked((uint)(ea.ExtensionAddress + (short)ea.Extension0)));
                    return;
                case M68kJitEaKind.PcIndex:
                    EmitLoadUIntConstant(il, ea.ExtensionAddress);
                    EmitV2ResolveIndex(il, context, ea.Extension0);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ldc_I4, unchecked((int)(sbyte)(ea.Extension0 & 0xFF)));
                    il.Emit(OpCodes.Add);
                    return;
                default:
                    throw new InvalidOperationException("The v2 JIT attempted to resolve an unsupported memory-read operand.");
            }
        }

        private static void EmitV2ResolveMemoryWriteAddress(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedEa ea,
            M68kOperandSize size)
        {
            switch (ea.Kind)
            {
                case M68kJitEaKind.AddressIndirect:
                    context.EmitLoadAddressRegister(ea.Register);
                    return;
                case M68kJitEaKind.AddressPostincrement:
                {
                    var address = il.DeclareLocal(typeof(uint));
                    var updated = il.DeclareLocal(typeof(uint));
                    context.EmitLoadAddressRegister(ea.Register);
                    il.Emit(OpCodes.Stloc, address);
                    il.Emit(OpCodes.Ldloc, address);
                    EmitLoadUIntConstant(il, AddressIncrement(ea.Register, size));
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Stloc, updated);
                    context.EmitStoreAddressRegister(ea.Register, updated);
                    il.Emit(OpCodes.Ldloc, address);
                    return;
                }
                case M68kJitEaKind.AddressPredecrement:
                {
                    var address = il.DeclareLocal(typeof(uint));
                    context.EmitLoadAddressRegister(ea.Register);
                    EmitLoadUIntConstant(il, AddressIncrement(ea.Register, size));
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Stloc, address);
                    context.EmitStoreAddressRegister(ea.Register, address);
                    il.Emit(OpCodes.Ldloc, address);
                    return;
                }
                case M68kJitEaKind.AddressDisplacement:
                    context.EmitLoadAddressRegister(ea.Register);
                    il.Emit(OpCodes.Ldc_I4, (int)(short)ea.Extension0);
                    il.Emit(OpCodes.Add);
                    return;
                case M68kJitEaKind.AddressIndex:
                    context.EmitLoadAddressRegister(ea.Register);
                    EmitV2ResolveIndex(il, context, ea.Extension0);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ldc_I4, unchecked((int)(sbyte)(ea.Extension0 & 0xFF)));
                    il.Emit(OpCodes.Add);
                    return;
                case M68kJitEaKind.AbsoluteWord:
                    EmitLoadUIntConstant(il, unchecked((uint)(short)ea.Extension0));
                    return;
                case M68kJitEaKind.AbsoluteLong:
                    EmitLoadUIntConstant(il, ((uint)ea.Extension0 << 16) | ea.Extension1);
                    return;
                default:
                    throw new InvalidOperationException("The v2 JIT attempted to resolve an unsupported memory-write operand.");
            }
        }

        private static void EmitV2ResolveIndex(ILGenerator il, V2EmitContext context, ushort extension)
        {
            var indexRegister = (extension >> 12) & 7;
            if ((extension & 0x8000) != 0)
            {
                context.EmitLoadAddressRegister(indexRegister);
            }
            else
            {
                context.EmitLoadDataRegister(indexRegister, M68kOperandSize.Long);
            }

            if ((extension & 0x0800) == 0)
            {
                il.Emit(OpCodes.Conv_I2);
                il.Emit(OpCodes.Conv_U4);
            }

            if (context.UseM68020BriefIndexedAddressing)
            {
                var scale = 1 << ((extension >> 9) & 3);
                if (scale != 1)
                {
                    EmitLoadUIntConstant(il, (uint)scale);
                    il.Emit(OpCodes.Mul);
                }
            }
        }

        private static void EmitV2ResolveAddress(ILGenerator il, V2EmitContext context, M68kDecodedEa ea)
        {
            switch (ea.Kind)
            {
                case M68kJitEaKind.AddressIndirect:
                    context.EmitLoadAddressRegister(ea.Register);
                    return;
                case M68kJitEaKind.AddressDisplacement:
                    context.EmitLoadAddressRegister(ea.Register);
                    il.Emit(OpCodes.Ldc_I4, (int)(short)ea.Extension0);
                    il.Emit(OpCodes.Add);
                    return;
                case M68kJitEaKind.AddressIndex:
                    context.EmitLoadAddressRegister(ea.Register);
                    EmitV2ResolveIndex(il, context, ea.Extension0);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ldc_I4, unchecked((int)(sbyte)(ea.Extension0 & 0xFF)));
                    il.Emit(OpCodes.Add);
                    return;
                case M68kJitEaKind.AbsoluteWord:
                    EmitLoadUIntConstant(il, unchecked((uint)(short)ea.Extension0));
                    return;
                case M68kJitEaKind.AbsoluteLong:
                    EmitLoadUIntConstant(il, ((uint)ea.Extension0 << 16) | ea.Extension1);
                    return;
                case M68kJitEaKind.PcDisplacement:
                    EmitLoadUIntConstant(il, unchecked((uint)(ea.ExtensionAddress + (short)ea.Extension0)));
                    return;
                case M68kJitEaKind.PcIndex:
                    EmitLoadUIntConstant(il, ea.ExtensionAddress);
                    EmitV2ResolveIndex(il, context, ea.Extension0);
                    il.Emit(OpCodes.Add);
                    il.Emit(OpCodes.Ldc_I4, unchecked((int)(sbyte)(ea.Extension0 & 0xFF)));
                    il.Emit(OpCodes.Add);
                    return;
                default:
                    throw new InvalidOperationException("The v2 JIT attempted to resolve an unsupported address-only operand.");
            }
        }

        private static void EmitV2ArithmeticResult(
            ILGenerator il,
            LocalBuilder destination,
            LocalBuilder source,
            LocalBuilder result,
            M68kOperandSize size,
            bool add)
        {
            il.Emit(OpCodes.Ldloc, destination);
            EmitLoadUIntConstant(il, M68kCpuState.Mask(size));
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, destination);
            il.Emit(OpCodes.Ldloc, source);
            EmitLoadUIntConstant(il, M68kCpuState.Mask(size));
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, source);
            il.Emit(OpCodes.Ldloc, destination);
            il.Emit(OpCodes.Ldloc, source);
            il.Emit(add ? OpCodes.Add : OpCodes.Sub);
            EmitLoadUIntConstant(il, M68kCpuState.Mask(size));
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Stloc, result);
        }

        private void RecordV2CompiledTrace(V2TraceTier tier)
        {
            _counters.V2TraceMethodsCompiled++;
            switch (tier)
            {
                case V2TraceTier.Tier3:
                    _counters.V2Tier3CompiledTraces++;
                    break;
                case V2TraceTier.Tier2:
                    _counters.V2Tier2CompiledTraces++;
                    break;
                case V2TraceTier.Tier1:
                    _counters.V2Tier1CompiledTraces++;
                    break;
                default:
                    _counters.V2Tier0CompiledTraces++;
                    break;
            }
        }

        private void RecordV2Rejection(V2TraceRejectionReason reason, M68kDecodedInstruction instruction = default)
        {
            _counters.V2RejectedCandidates++;
            switch (reason)
            {
                case V2TraceRejectionReason.ChipRam:
                    _counters.V2RejectedChipRam++;
                    break;
                case V2TraceRejectionReason.HostTrap:
                    _counters.V2RejectedHostTrap++;
                    break;
                case V2TraceRejectionReason.DecodeFailure:
                    _counters.V2RejectedDecode++;
                    break;
                case V2TraceRejectionReason.UnsupportedEa:
                    _counters.V2RejectedUnsupportedEa++;
                    RecordV2UnsupportedInstruction(reason, instruction);
                    break;
                case V2TraceRejectionReason.UnsupportedOperation:
                    _counters.V2RejectedUnsupportedOperation++;
                    RecordV2UnsupportedInstruction(reason, instruction);
                    break;
                case V2TraceRejectionReason.Budget:
                    _counters.V2RejectedBudget++;
                    break;
                default:
                    _counters.V2RejectedEmpty++;
                    break;
            }
        }

        private void RecordV2UnsupportedInstruction(V2TraceRejectionReason reason, M68kDecodedInstruction instruction)
        {
            if (!HasDecodedInstruction(instruction))
            {
                return;
            }

            if (reason == V2TraceRejectionReason.UnsupportedEa)
            {
                IncrementV2Diagnostic(_v2UnsupportedEaCauses, FormatV2InstructionCause(instruction));
            }
            else if (reason == V2TraceRejectionReason.UnsupportedOperation)
            {
                IncrementV2Diagnostic(_v2UnsupportedOperationCauses, FormatV2InstructionCause(instruction));
            }
        }

        private void RecordV2GraphHoleCause(uint target)
        {
            if (_amigaBus == null)
            {
                IncrementV2Diagnostic(_v2GraphHoleCauses, "no-bus");
                return;
            }

            if (!M68kDecoder.TryDecode(_amigaBus, target, out var instruction, out var reason, _cpuModel))
            {
                var opcode = _amigaBus.ReadHostWord(target);
                IncrementV2Diagnostic(
                    _v2GraphHoleCauses,
                    "decode:" + reason + "@0x" + Normalize(target).ToString("X6") + "/0x" + opcode.ToString("X4"));
                return;
            }

            if (IsV2Instruction(instruction, out _))
            {
                IncrementV2Diagnostic(_v2GraphHoleCauses, "uncollected:" + FormatV2InstructionCause(instruction));
                return;
            }

            IncrementV2Diagnostic(_v2GraphHoleCauses, FormatV2InstructionCause(instruction));
        }

        private void RecordV2TraceHandoffBlock(string reason, uint target, bool countFailure = true)
        {
            if (countFailure)
                _counters.V2TraceHandoffFailures++;
            if (!TraceAttributionEnabled)
                return;

            if (string.IsNullOrEmpty(reason))
            {
                reason = "unknown";
            }

            if (_amigaBus == null)
            {
                RecordV2TraceHandoffDiagnostic(reason + ":no-bus", countFailure);
                return;
            }

            if (_amigaBus.IsChipRamAddress(target))
            {
                RecordV2TraceHandoffDiagnostic(reason + ":chip", countFailure);
                return;
            }

            if (!M68kDecoder.TryDecode(_amigaBus, target, out var instruction, out var decodeReason, _cpuModel))
            {
                var opcode = _amigaBus.ReadHostWord(target);
                RecordV2TraceHandoffDiagnostic(
                    reason + ":decode:" + decodeReason + "@0x" + Normalize(target).ToString("X6") + "/0x" + opcode.ToString("X4"),
                    countFailure);
                return;
            }

            RecordV2TraceHandoffDiagnostic(
                reason + ":" + FormatV2InstructionCause(instruction),
                countFailure);
        }

        private void RecordV2TraceHandoffDiagnostic(string diagnostic, bool countFailure)
        {
            IncrementV2Diagnostic(_v2TraceHandoffBlockCauses, diagnostic);
            if (!countFailure)
            {
                return;
            }

            IncrementV2Diagnostic(_v2TraceHandoffFailureCauses, diagnostic);
        }

        private void RecordV2BranchPressureLimitCause(uint target)
        {
            if (_amigaBus == null)
            {
                IncrementV2Diagnostic(_v2BranchPressureLimitCauses, "no-bus");
                return;
            }

            if (_amigaBus.IsChipRamAddress(target))
            {
                IncrementV2Diagnostic(_v2BranchPressureLimitCauses, "chip");
                return;
            }

            if (!M68kDecoder.TryDecode(_amigaBus, target, out var instruction, out var decodeReason, _cpuModel))
            {
                var opcode = _amigaBus.ReadHostWord(target);
                IncrementV2Diagnostic(
                    _v2BranchPressureLimitCauses,
                    "decode:" + decodeReason + "@0x" + Normalize(target).ToString("X6") + "/0x" + opcode.ToString("X4"));
                return;
            }

            IncrementV2Diagnostic(_v2BranchPressureLimitCauses, FormatV2InstructionCause(instruction));
        }

        private void RecordV2BranchPressureTargetState(string state, uint target)
        {
            if (string.IsNullOrEmpty(state))
            {
                state = "unknown";
            }

            if (_amigaBus == null)
            {
                IncrementV2Diagnostic(_v2BranchPressureTargetStates, state + ":no-bus");
                return;
            }

            if (_amigaBus.IsChipRamAddress(target))
            {
                IncrementV2Diagnostic(_v2BranchPressureTargetStates, state + ":chip");
                return;
            }

            if (!M68kDecoder.TryDecode(_amigaBus, target, out var instruction, out var decodeReason, _cpuModel))
            {
                var opcode = _amigaBus.ReadHostWord(target);
                IncrementV2Diagnostic(
                    _v2BranchPressureTargetStates,
                    state + ":decode:" + decodeReason + "@0x" + Normalize(target).ToString("X6") + "/0x" + opcode.ToString("X4"));
                return;
            }

            IncrementV2Diagnostic(
                _v2BranchPressureTargetStates,
                state + ":" + FormatV2InstructionCause(instruction));
        }

        private static bool HasDecodedInstruction(M68kDecodedInstruction instruction)
            => instruction.Opcode != 0 || instruction.ProgramCounter != 0;

        private static void IncrementV2Diagnostic(Dictionary<string, long> counters, string key)
        {
            counters.TryGetValue(key, out var count);
            counters[key] = count + 1;
        }

        private static void RecordTraceBatchDiagnostics(
            Dictionary<string, long> lengthBuckets,
            Dictionary<string, long> wakeSources,
            int instructionCount,
            IM68kInstructionBoundary boundary)
        {
            IncrementV2Diagnostic(lengthBuckets, GetBatchLengthBucket(instructionCount));
            if (boundary is IM68kTraceBatchDiagnosticsBoundary diagnosticsBoundary)
            {
                IncrementV2Diagnostic(wakeSources, FormatTraceBatchWakeSource(diagnosticsBoundary.LastTraceBatchWakeSource));
            }
        }

        private static string GetBatchLengthBucket(int instructionCount)
        {
            if (instructionCount <= 1)
            {
                return "1";
            }

            if (instructionCount == 2)
            {
                return "2";
            }

            if (instructionCount <= 4)
            {
                return "3-4";
            }

            if (instructionCount <= 8)
            {
                return "5-8";
            }

            if (instructionCount <= 16)
            {
                return "9-16";
            }

            if (instructionCount <= 32)
            {
                return "17-32";
            }

            if (instructionCount <= 64)
            {
                return "33-64";
            }

            return "65+";
        }

        private static string FormatTraceBatchWakeSource(M68kTraceBatchWakeSource source)
        {
            return source switch
            {
                M68kTraceBatchWakeSource.TargetCycle => "target-cycle",
                M68kTraceBatchWakeSource.PendingInterrupt => "pending-interrupt",
                M68kTraceBatchWakeSource.VerticalBlank => "vblank",
                M68kTraceBatchWakeSource.HorizontalSyncTod => "hsync-tod",
                M68kTraceBatchWakeSource.CiaTimer => "cia-timer",
                M68kTraceBatchWakeSource.Disk => "disk",
                M68kTraceBatchWakeSource.Paula => "paula",
                M68kTraceBatchWakeSource.Copper => "copper",
                M68kTraceBatchWakeSource.Blitter => "blitter",
                _ => "unknown"
            };
        }

        private static string FormatBatchLengthHistogram(Dictionary<string, long> counters)
        {
            if (counters.Count == 0)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            AppendBatchLengthBucket(builder, counters, "1");
            AppendBatchLengthBucket(builder, counters, "2");
            AppendBatchLengthBucket(builder, counters, "3-4");
            AppendBatchLengthBucket(builder, counters, "5-8");
            AppendBatchLengthBucket(builder, counters, "9-16");
            AppendBatchLengthBucket(builder, counters, "17-32");
            AppendBatchLengthBucket(builder, counters, "33-64");
            AppendBatchLengthBucket(builder, counters, "65+");
            return builder.ToString();
        }

        private static void AppendBatchLengthBucket(StringBuilder builder, Dictionary<string, long> counters, string bucket)
        {
            if (!counters.TryGetValue(bucket, out var count) || count == 0)
            {
                return;
            }

            if (builder.Length > 0)
            {
                builder.Append('|');
            }

            builder.Append(bucket);
            builder.Append(':');
            builder.Append(count);
        }

        private static string FormatV2DiagnosticTop(Dictionary<string, long> counters)
        {
            if (counters.Count == 0)
            {
                return string.Empty;
            }

            var entries = new List<KeyValuePair<string, long>>(counters);
            entries.Sort((left, right) =>
            {
                var countComparison = right.Value.CompareTo(left.Value);
                return countComparison != 0
                    ? countComparison
                    : string.CompareOrdinal(left.Key, right.Key);
            });

            var builder = new StringBuilder();
            var count = Math.Min(V2DiagnosticTopCount, entries.Count);
            for (var i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    builder.Append('|');
                }

                builder.Append(SanitizeV2DiagnosticText(entries[i].Key));
                builder.Append(':');
                builder.Append(entries[i].Value);
            }

            return builder.ToString();
        }

        private static string FormatFallbackReasonTop(Dictionary<M68kJitFallbackReason, long> counters)
        {
            if (counters.Count == 0)
            {
                return string.Empty;
            }

            var entries = new List<KeyValuePair<M68kJitFallbackReason, long>>(counters);
            entries.Sort((left, right) =>
            {
                var countComparison = right.Value.CompareTo(left.Value);
                return countComparison != 0
                    ? countComparison
                    : string.CompareOrdinal(FormatFallbackReason(left.Key), FormatFallbackReason(right.Key));
            });

            var builder = new StringBuilder();
            var count = Math.Min(V2DiagnosticTopCount, entries.Count);
            for (var i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    builder.Append('|');
                }

                builder.Append(FormatFallbackReason(entries[i].Key));
                builder.Append(':');
                builder.Append(entries[i].Value);
            }

            return builder.ToString();
        }

        private static string FormatFallbackInstructionTop(Dictionary<M68kJitFallbackInstructionKey, long> counters)
        {
            if (counters.Count == 0)
            {
                return string.Empty;
            }

            var entries = new List<KeyValuePair<M68kJitFallbackInstructionKey, long>>(counters);
            entries.Sort((left, right) =>
            {
                var countComparison = right.Value.CompareTo(left.Value);
                if (countComparison != 0)
                {
                    return countComparison;
                }

                var reasonComparison = string.CompareOrdinal(
                    FormatFallbackReason(left.Key.Reason),
                    FormatFallbackReason(right.Key.Reason));
                return reasonComparison != 0
                    ? reasonComparison
                    : string.CompareOrdinal(left.Key.Cause, right.Key.Cause);
            });

            var builder = new StringBuilder();
            var count = Math.Min(V2DiagnosticTopCount, entries.Count);
            for (var i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    builder.Append('|');
                }

                builder.Append(FormatFallbackReason(entries[i].Key.Reason));
                builder.Append(':');
                builder.Append(SanitizeV2DiagnosticText(entries[i].Key.Cause));
                builder.Append(':');
                builder.Append(entries[i].Value);
            }

            return builder.ToString();
        }

        private string FormatFallbackRootTop(Dictionary<M68kJitFallbackRootKey, long> counters)
        {
            if (counters.Count == 0)
            {
                return string.Empty;
            }

            var entries = new List<KeyValuePair<M68kJitFallbackRootKey, long>>(counters);
            entries.Sort((left, right) =>
            {
                var countComparison = right.Value.CompareTo(left.Value);
                if (countComparison != 0)
                {
                    return countComparison;
                }

                var reasonComparison = string.CompareOrdinal(
                    FormatFallbackReason(left.Key.Reason),
                    FormatFallbackReason(right.Key.Reason));
                return reasonComparison != 0
                    ? reasonComparison
                    : left.Key.CauseKey.CompareTo(right.Key.CauseKey);
            });

            var builder = new StringBuilder();
            var count = Math.Min(V2DiagnosticTopCount, entries.Count);
            for (var i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    builder.Append('|');
                }

                var key = entries[i].Key;
                builder.Append(FormatFallbackReason(key.Reason));
                builder.Append(":0x");
                builder.Append(((uint)(key.CauseKey >> 17)).ToString("X6"));
                builder.Append(' ');
                builder.Append(SanitizeV2DiagnosticText(_fallbackInstructionCauseCache[key.CauseKey]));
                builder.Append(':');
                builder.Append(entries[i].Value);
            }

            return builder.ToString();
        }

        private static string FormatFallbackReason(M68kJitFallbackReason reason)
            => reason switch
            {
                M68kJitFallbackReason.CacheState => "cache-state",
                M68kJitFallbackReason.IneligibleAddress => "ineligible",
                M68kJitFallbackReason.NoTrace => "no-trace",
                M68kJitFallbackReason.Warming => "warming",
                M68kJitFallbackReason.Blacklisted => "blacklisted",
                M68kJitFallbackReason.GenerationMismatch => "generation",
                M68kJitFallbackReason.V2ExecuteZero => "v2-zero",
                M68kJitFallbackReason.PureBatchExecuteZero => "pure-zero",
                M68kJitFallbackReason.NoCompiledDelegate => "no-compiled",
                M68kJitFallbackReason.V2OnlyNoBatch => "v2-only-no-batch",
                M68kJitFallbackReason.ClassicSideExit => "classic-side-exit",
                M68kJitFallbackReason.ExactM68000Pipeline => "exact-68000-pipeline",
                M68kJitFallbackReason.M68040Translation => "040-translation",
                M68kJitFallbackReason.Stopped => "stopped",
                _ => "unknown"
            };

        private static string SanitizeV2DiagnosticText(string value)
            => value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

        private static string FormatV2InstructionCause(M68kDecodedInstruction instruction)
        {
            var operation = FormatV2OperationName(instruction.Operation);
            var size = FormatV2OperandSize(instruction);
            var source = FormatV2Source(instruction);
            var destination = FormatV2Destination(instruction);
            if (source.Length > 0 && destination.Length > 0)
            {
                return operation + size + " " + source + "->" + destination;
            }

            if (source.Length > 0)
            {
                return operation + size + " " + source;
            }

            if (destination.Length > 0)
            {
                return operation + size + " " + destination;
            }

            return operation + size;
        }

        private static string FormatV2Source(M68kDecodedInstruction instruction)
        {
            if (instruction.Source.Kind != M68kJitEaKind.None)
            {
                return FormatV2Ea(instruction.Source);
            }

            return instruction.Operation switch
            {
                M68kJitOperation.Moveq => "#imm",
                M68kJitOperation.Addq or M68kJitOperation.Subq => "#q",
                M68kJitOperation.ShiftRegister => (instruction.Variant & 8) != 0 ? "Dn" : "#n",
                M68kJitOperation.OriToCcr or
                M68kJitOperation.OriToSr or
                M68kJitOperation.AndiToCcr or
                M68kJitOperation.AndiToSr or
                M68kJitOperation.EoriToCcr or
                M68kJitOperation.EoriToSr or
                M68kJitOperation.MoveToCcr or
                M68kJitOperation.MoveToSr => "#imm",
                _ => string.Empty
            };
        }

        private static string FormatV2Destination(M68kDecodedInstruction instruction)
        {
            if (instruction.Destination.Kind != M68kJitEaKind.None)
            {
                return FormatV2Ea(instruction.Destination);
            }

            return instruction.Operation switch
            {
                M68kJitOperation.Moveq or
                M68kJitOperation.Mulu or
                M68kJitOperation.Muls or
                M68kJitOperation.Divu or
                M68kJitOperation.Divs or
                M68kJitOperation.ShiftRegister => "Dn",
                M68kJitOperation.Add or M68kJitOperation.Sub when instruction.Variant == 2 => "An",
                M68kJitOperation.Cmpa => "An",
                M68kJitOperation.OriToCcr or M68kJitOperation.AndiToCcr or M68kJitOperation.EoriToCcr or M68kJitOperation.MoveToCcr => "CCR",
                M68kJitOperation.OriToSr or M68kJitOperation.AndiToSr or M68kJitOperation.EoriToSr or M68kJitOperation.MoveToSr => "SR",
                _ => string.Empty
            };
        }

        private static string FormatV2Ea(M68kDecodedEa ea)
            => ea.Kind switch
            {
                M68kJitEaKind.DataRegister => "Dn",
                M68kJitEaKind.AddressRegister => "An",
                M68kJitEaKind.AddressIndirect => "(An)",
                M68kJitEaKind.AddressPostincrement => "(An)+",
                M68kJitEaKind.AddressPredecrement => "-(An)",
                M68kJitEaKind.AddressDisplacement => "d16(An)",
                M68kJitEaKind.AddressIndex => "d8(An,Xn)",
                M68kJitEaKind.AbsoluteWord => "abs.W",
                M68kJitEaKind.AbsoluteLong => "abs.L",
                M68kJitEaKind.PcDisplacement => "d16(PC)",
                M68kJitEaKind.PcIndex => "d8(PC,Xn)",
                M68kJitEaKind.Immediate => "#imm",
                _ => string.Empty
            };

        private static string FormatV2OperandSize(M68kDecodedInstruction instruction)
            => instruction.Operation switch
            {
                M68kJitOperation.Bra or
                M68kJitOperation.Bcc or
                M68kJitOperation.Bsr or
                M68kJitOperation.Dbcc or
                M68kJitOperation.Jmp or
                M68kJitOperation.Jsr or
                M68kJitOperation.Rts or
                M68kJitOperation.OriToCcr or
                M68kJitOperation.OriToSr or
                M68kJitOperation.AndiToCcr or
                M68kJitOperation.AndiToSr or
                M68kJitOperation.EoriToCcr or
                M68kJitOperation.EoriToSr or
                M68kJitOperation.MoveToCcr or
                M68kJitOperation.MoveToSr or
                M68kJitOperation.Pea => string.Empty,
                M68kJitOperation.ExtWord => ".W",
                M68kJitOperation.ExtLong => ".L",
                _ => instruction.Size switch
                {
                    M68kOperandSize.Byte => ".B",
                    M68kOperandSize.Word => ".W",
                    M68kOperandSize.Long => ".L",
                    _ => string.Empty
                }
            };

        private static string FormatV2OperationName(M68kJitOperation operation)
            => operation switch
            {
                M68kJitOperation.Moveq => "MOVEQ",
                M68kJitOperation.Movea => "MOVEA",
                M68kJitOperation.Cmpi => "CMPI",
                M68kJitOperation.Cmpa => "CMPA",
                M68kJitOperation.Cmpm => "CMPM",
                M68kJitOperation.Addi => "ADDI",
                M68kJitOperation.Addq => "ADDQ",
                M68kJitOperation.Subi => "SUBI",
                M68kJitOperation.Subq => "SUBQ",
                M68kJitOperation.Andi => "ANDI",
                M68kJitOperation.Ori => "ORI",
                M68kJitOperation.Eori => "EORI",
                M68kJitOperation.Bcc => "Bcc",
                M68kJitOperation.Dbcc => "DBcc",
                M68kJitOperation.Bsr => "BSR",
                M68kJitOperation.Jmp => "JMP",
                M68kJitOperation.Jsr => "JSR",
                M68kJitOperation.Rts => "RTS",
                M68kJitOperation.Movem => "MOVEM",
                M68kJitOperation.ExtWord or M68kJitOperation.ExtLong => "EXT",
                M68kJitOperation.Mulu => "MULU",
                M68kJitOperation.Muls => "MULS",
                M68kJitOperation.Divu => "DIVU",
                M68kJitOperation.Divs => "DIVS",
                M68kJitOperation.ShiftRegister => "SHIFT",
                M68kJitOperation.BitImmediate => "BITI",
                M68kJitOperation.BitDynamic => "BITD",
                M68kJitOperation.OriToCcr or M68kJitOperation.OriToSr => "ORI",
                M68kJitOperation.AndiToCcr or M68kJitOperation.AndiToSr => "ANDI",
                M68kJitOperation.EoriToCcr or M68kJitOperation.EoriToSr => "EORI",
                M68kJitOperation.MoveToCcr or M68kJitOperation.MoveToSr => "MOVE",
                M68kJitOperation.Pea => "PEA",
                _ => operation.ToString().ToUpperInvariant()
            };

        private void RecordV2LazyWriteback()
        {
            _counters.V2LazyWritebacks++;
        }

        private void RecordV2ZeroWaitTraceStats(
            int readRealFast,
            int readRom,
            int readOverlay,
            int writeRealFast,
            int slowReads,
            int slowWrites)
        {
            _counters.V2ZeroWaitReadRealFast += readRealFast;
            _counters.V2ZeroWaitReadRom += readRom;
            _counters.V2ZeroWaitReadOverlay += readOverlay;
            _counters.V2ZeroWaitWriteRealFast += writeRealFast;
            _counters.V2ZeroWaitReadSlow += slowReads;
            _counters.V2ZeroWaitWriteSlow += slowWrites;
        }

        private void RecordV2OutOfBlockSideExit(uint root, uint target, uint codeStart, int byteLength, bool isFallthrough)
        {
            _counters.V2SideExits++;
            _counters.V2SideExitOutOfBlockBranch++;
            _v2TraceBranchExits.TryGetValue(root, out var exits);
            exits++;
            _v2TraceBranchExits[root] = exits;
            RecordV2TierCeilingBranchExit(root, target, exits);
            if (isFallthrough)
            {
                _counters.V2SideExitConditionalFallthrough++;
            }

            if (_amigaBus != null && _amigaBus.IsChipRamAddress(target))
            {
                _counters.V2SideExitChipRam++;
                return;
            }

            if (target < codeStart)
            {
                _counters.V2SideExitBeforeGraph++;
                return;
            }

            if (target >= Normalize(codeStart + (uint)byteLength))
            {
                _counters.V2SideExitBeyondGraph++;
                return;
            }

            if (TryFillV2GraphHoleTarget(target))
            {
                return;
            }

            _counters.V2SideExitGraphHole++;
            RecordV2GraphHoleCause(target);
            RecordV2UnsupportedGraphHoleExit(root, target);
        }

        private bool TryFillV2GraphHoleTarget(uint target)
        {
            if (!_v2Enabled ||
                _amigaBus == null ||
                _amigaBus.IsChipRamAddress(target))
            {
                return false;
            }

            if (_traces.TryGetValue(target, out var existing))
            {
                return TryValidateTraceGeneration(target, ref existing) &&
                    IsV2GraphHoleTargetChainable(existing);
            }

            if (_asyncJitEnabled)
            {
                _v2UnsupportedGraphHoleExits.TryGetValue(target, out var holePressure);
                if (TryQueueAsyncTraceCompilation(
                    target,
                    V2TraceTier.Tier0,
                    M68kJitCompileReason.GraphHole,
                    CalculateAsyncCompilePriority(
                        target,
                        V2TraceTier.Tier0,
                        M68kJitCompileReason.GraphHole,
                        holePressure,
                        holePressure,
                        hasInternalLoop: false),
                    branchPressurePromotion: false) ||
                    !_asyncJitSyncFallbackEnabled)
                {
                    return false;
                }
            }

            if (!TryCompileTrace(target, out var trace))
            {
                return false;
            }

            AddTrace(trace);
            _counters.CompiledTraces++;
            _counters.V2GraphHoleTargetCompiles++;
            return IsV2GraphHoleTargetChainable(trace);
        }

        private bool IsV2GraphHoleTargetChainable(TraceEntry trace)
        {
            return trace.V2Compiled != null &&
                !_v2DisabledRoots.Contains(trace.Root) &&
                (trace.V2PureCpuBatchEligible || _v2BusAccessEnabled);
        }

        private void RecordV2TierCeilingBranchExit(uint root, uint target, int exits)
        {
            if (exits < V2TierCeilingBranchExitLimitExits)
                return;

            var key = GetV2HandoffCacheKey(root, target);
            // A linked target is still validated when the handoff executes.
            // Replacement, invalidation and disablement remove its link.
            if (_uncachedFastRamTraces && !TraceAttributionEnabled &&
                _v2HandoffTraceCache.Contains(key) && !_v2HandoffBlockCache.ContainsKey(key) &&
                _v2BranchPressureLimitedTargets.Contains(key))
                return;

            if (_v2DisabledRoots.Contains(root) ||
                !_traces.TryGetValue(root, out var trace) ||
                trace.V2Compiled == null ||
                CanV2RootPromoteFurther(trace))
            {
                return;
            }

            var firstLimitedTarget = _v2BranchPressureLimitedTargets.Add(key);
            var state = TryQueueV2BranchPressureTarget(root, target, exits, firstLimitedTarget);
            if (TraceAttributionEnabled)
            {
                RecordV2BranchPressureLimitCause(target);
                RecordV2BranchPressureTargetState(state, target);
            }
            if (_v2BranchPressureLimitedRoots.Add(root))
            {
                _counters.V2BranchPressureLimitedRoots++;
            }
        }

        private string TryQueueV2BranchPressureTarget(uint sourceRoot, uint target, int exits, bool firstLimitedTarget)
        {
            if (!_v2Enabled)
            {
                return "disabled";
            }

            if (_amigaBus == null)
            {
                return "no-bus";
            }

            if (_amigaBus.IsChipRamAddress(target))
            {
                return "chip";
            }

            target = Normalize(target);
            if (_traces.TryGetValue(target, out var existing))
            {
                if (TryValidateTraceGeneration(target, ref existing) &&
                    IsV2GraphHoleTargetChainable(existing))
                {
                    _v2BranchPressureQueuedTargets.Remove(target);
                    CacheV2HandoffTrace(sourceRoot, target, existing);
                    return "linked";
                }

                return "existing-unusable";
            }

            if (_v2BranchPressureQueuedTargets.Contains(target))
            {
                return "pending";
            }

            if (!firstLimitedTarget && (exits & (exits - 1)) != 0)
            {
                return "throttled";
            }

            if (!_asyncJitEnabled)
            {
                return "async-disabled";
            }

            if (!TryQueueAsyncTraceCompilation(
                target,
                V2TraceTier.Tier0,
                M68kJitCompileReason.BranchPressure,
                CalculateAsyncCompilePriority(
                    target,
                    V2TraceTier.Tier0,
                    M68kJitCompileReason.BranchPressure,
                    exits,
                    exits,
                    hasInternalLoop: false),
                branchPressurePromotion: false,
                out var queueResult))
            {
                return "snapshot-failed";
            }

            if (queueResult is
                M68kAsyncJitQueueResult.Queued or
                M68kAsyncJitQueueResult.DedupedPending or
                M68kAsyncJitQueueResult.DedupedCompiling)
            {
                _v2BranchPressureQueuedTargets.Add(target);
            }

            return queueResult switch
            {
                M68kAsyncJitQueueResult.Queued => "queued",
                M68kAsyncJitQueueResult.DedupedPending => "deduped-pending",
                M68kAsyncJitQueueResult.DedupedCompiling => "deduped-compiling",
                M68kAsyncJitQueueResult.Dropped => "dropped",
                _ => "queue-unknown"
            };
        }

        private void RecordV2ZeroInstructionExit(uint root)
        {
            _v2ZeroInstructionExits.TryGetValue(root, out var exits);
            exits++;
            _v2ZeroInstructionExits[root] = exits;
            if (exits < V2ZeroInstructionExitDisableExits || _v2DisabledRoots.Contains(root))
            {
                return;
            }

            DisableV2Root(root, "entry");
            _counters.V2DisabledEntryMismatchRoots++;
        }

        private bool CanV2RootPromoteFurther(TraceEntry trace)
        {
            return CanUseV2PromotionTier(trace, V2TraceTier.Tier1) ||
                CanUseV2PromotionTier(trace, V2TraceTier.Tier2) ||
                CanUseV2PromotionTier(trace, V2TraceTier.Tier3);
        }

        private bool CanUseV2PromotionTier(TraceEntry trace, V2TraceTier tier)
        {
            return tier > trace.V2Tier &&
                (tier != V2TraceTier.Tier3 || _v2Tier3Enabled) &&
                !IsV2PromotionTierBlocked(trace.Root, tier);
        }

        private void RecordV2UnsupportedGraphHoleExit(uint root, uint target)
        {
            if (!IsUnsupportedV2GraphHole(target))
            {
                return;
            }

            _v2UnsupportedGraphHoleExits.TryGetValue(root, out var exits);
            exits++;
            _v2UnsupportedGraphHoleExits[root] = exits;
            if (exits < V2UnsupportedGraphHoleDisableExits || _v2DisabledRoots.Contains(root))
            {
                return;
            }

            DisableV2Root(root, "hole");
            _counters.V2DisabledGraphHoleRoots++;
        }

        private void DisableV2Root(uint root, string reason)
        {
            root = Normalize(root);
            _v2DisabledRoots.Add(root);
            _v2DisabledRootReasons[root] = reason;
            if (_uncachedFastRamTraces)
                RemoveV2HandoffCacheEntries(root);
        }

        private string GetV2DisabledRootBlockReason(uint root)
        {
            return _v2DisabledRootReasons.TryGetValue(Normalize(root), out var reason) &&
                !string.IsNullOrEmpty(reason)
                    ? "disabled-" + reason
                    : "disabled";
        }

        private bool IsUnsupportedV2GraphHole(uint target)
        {
            if (_amigaBus == null ||
                _amigaBus.IsChipRamAddress(target) ||
                !M68kDecoder.TryDecode(_amigaBus, target, out var instruction, out _, _cpuModel))
            {
                return false;
            }

            if (!IsV2Instruction(instruction, out _))
            {
                return true;
            }

            return !IsV2PureCpuInstruction(instruction);
        }

        private int MaterializeV2Flags(
            int status,
            int kind,
            uint destination,
            uint source,
            uint result,
            int sizeValue)
        {
            if (kind == (int)V2PendingFlags.None)
            {
                return status;
            }

            _counters.V2FlagMaterializations++;
            var size = (M68kOperandSize)sizeValue;
            var mask = M68kCpuState.Mask(size);
            var sign = M68kCpuState.SignBit(size);
            destination &= mask;
            source &= mask;
            result &= mask;
            status &= ~LogicFlags;
            if (result == 0)
            {
                status |= M68kCpuState.Zero;
            }

            if ((result & sign) != 0)
            {
                status |= M68kCpuState.Negative;
            }

            if (kind == (int)V2PendingFlags.Logic)
            {
                return status;
            }

            bool carry;
            bool overflow;
            if (kind == (int)V2PendingFlags.Add)
            {
                var full = (ulong)destination + source;
                carry = full > mask;
                overflow = (~(destination ^ source) & (destination ^ result) & sign) != 0;
            }
            else
            {
                carry = source > destination;
                overflow = ((destination ^ source) & (destination ^ result) & sign) != 0;
            }

            if (overflow)
            {
                status |= M68kCpuState.Overflow;
            }

            if (carry)
            {
                status |= M68kCpuState.Carry;
            }

            return status;
        }

        private bool CheckV2ConditionFromPendingFlags(
            int status,
            int kind,
            uint destination,
            uint source,
            uint result,
            int sizeValue,
            int condition)
        {
            if (kind == (int)V2PendingFlags.None)
            {
                _counters.V2BranchStatusFlagChecks++;
                return CheckV2Condition(status, condition);
            }

            _counters.V2BranchPendingFlagChecks++;
            var size = (M68kOperandSize)sizeValue;
            var mask = M68kCpuState.Mask(size);
            var sign = M68kCpuState.SignBit(size);
            destination &= mask;
            source &= mask;
            result &= mask;
            var c = false;
            var v = false;
            var z = result == 0;
            var n = (result & sign) != 0;

            if (kind == (int)V2PendingFlags.Add)
            {
                var full = (ulong)destination + source;
                c = full > mask;
                v = (~(destination ^ source) & (destination ^ result) & sign) != 0;
            }
            else if (kind == (int)V2PendingFlags.Subtract)
            {
                c = source > destination;
                v = ((destination ^ source) & (destination ^ result) & sign) != 0;
            }

            return M68kIntegerSemantics.EvaluateCondition(c, z, n, v, condition);
        }

        private static void EmitV2MoveToStatus(
            ILGenerator il,
            V2EmitContext context,
            M68kDecodedInstruction instruction,
            Label exit)
        {
            context.EmitStoreState(recordLazyWriteback: false);
            context.EmitBeginCoreInstructionCycleFloor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, (int)instruction.Operation);
            EmitV2EaArguments(il, instruction.Source);
            il.Emit(OpCodes.Call, ExecuteMoveToStatusForV2BatchMethod);
            il.Emit(OpCodes.Pop);
            context.EmitReloadState();
            il.Emit(OpCodes.Br, exit);
        }

        private static bool CheckV2Condition(int status, int condition)
            => M68kIntegerSemantics.EvaluateCondition((ushort)status, condition);

        private static void EmitLoadUIntConstant(ILGenerator il, uint value)
        {
            il.Emit(OpCodes.Ldc_I4, unchecked((int)value));
        }

        private static MethodInfo GetInstanceMethod(string name)
        {
            return typeof(M68kJitCore).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new MissingMethodException(typeof(M68kJitCore).FullName, name);
        }

        private bool CanEnterCompiledInstruction(
            int maxInstructions,
            int executedInstructions,
            long targetCycle,
            IM68kInstructionBoundary boundary)
        {
            if (State.Halted ||
                State.Stopped ||
                executedInstructions >= maxInstructions ||
                State.Cycles >= targetCycle)
            {
                _counters.BoundarySideExits++;
                return false;
            }

            if (!boundary.BeforeInstruction())
            {
                _counters.BoundarySideExits++;
                return false;
            }

            return true;
        }

        private bool CanEnterPureCompiledInstruction(
            int maxInstructions,
            int executedInstructions,
            long targetCycle)
        {
            return !State.Halted &&
                !State.Stopped &&
                executedInstructions < maxInstructions &&
                State.Cycles < targetCycle;
        }

        private bool BeginCompiledInstruction(
            uint programCounter,
            ushort expectedOpcode,
            uint nextProgramCounter,
            M68000CompiledMicrosequenceKind microsequenceKind,
            int extensionCount,
            ushort expectedExtension0,
            bool checkEntryFetch)
        {
            programCounter = Normalize(programCounter);
            _compiledInstructionPreviousCycle = State.Cycles;
            if (State.ProgramCounter != programCounter)
            {
                return false;
            }

            if (checkEntryFetch && TryGetCompiledFetchFault(programCounter, out var fetchFault))
            {
                throw new M68040MmuFaultException(fetchFault) { CompiledInstructionsBeforeFault = 0 };
            }

            var cycle = State.Cycles;
            if (!BeginM68000CompiledPipelineInstruction(
                programCounter, expectedOpcode, microsequenceKind, extensionCount, expectedExtension0, ref cycle))
            {
                return false;
            }
            State.Cycles = cycle;

            State.LastOpcode = expectedOpcode;
            State.LastInstructionProgramCounter = programCounter;
            State.ProgramCounter = Normalize(nextProgramCounter);
            _instructionFrequency.Record(programCounter, expectedOpcode);
            _compiledInstructionCycleFloorActive = true;
            _classicCompiledTimingActive = true;
            _classicCompiledPrefetchHandled = false;
            if (!_classicCompiledBusSynchronized)
            {
                _classicCompiledCpuBusCycle = _compiledInstructionPreviousCycle + 4;
                _classicCompiledBusSynchronized = true;
            }

            return true;
        }

        private bool BeginM68000CompiledPipelineInstruction(
            uint programCounter,
            ushort expectedOpcode,
            M68000CompiledMicrosequenceKind microsequenceKind,
            int extensionCount,
            ushort expectedExtension0,
            ref long cycle)
        {
            _compiledInstructionPreviousCycle = cycle;
            _compiledM68000PipelineActive = false;
            _compiledM68000Microsequence = default;
            if (_cpuModel == M68kJitCpuModel.M68000 && _m68000PipelineStateValid)
            {
                var microsequence = new M68000MicrosequenceDescriptor(microsequenceKind);
                var originalPipeline = _m68000PipelineState;
                var entryPipeline = originalPipeline with
                {
                    PublicationGroup = _m68000PipelineState.PublicationGroup + 1
                };
                _m68000PipelineState = entryPipeline;
                _compiledM68000PublicationContext = new M68kInstructionFetchPublicationContext(
                    entryPipeline.PublicationGroup,
                    entryPipeline.NextBusTransferCycle,
                    entryPipeline.PrefetchCount,
                    entryPipeline.ReadyCycle0,
                    entryPipeline.ReadyCycle1,
                    entryPipeline.TimingToken0,
                    entryPipeline.TimingToken1,
                    _compiledInstructionPreviousCycle,
                    IplPipelineState: entryPipeline.IplPipelineState,
                    LastInterruptSampleCycle:
                        entryPipeline.LastInterruptSampleCycle);
                if (!microsequence.CanCompileExactly ||
                    !TryConsumeCompiledM68000Instruction(
                        programCounter,
                        expectedOpcode,
                        microsequence.ExtensionWordsToConsume == 0 ? 0 : extensionCount,
                        expectedExtension0,
                        ref cycle))
                {
                    _m68000PipelineState = originalPipeline;
                    return false;
                }

                // The opcode and its immediate each consume and refill one queue slot.
                // Both fetches belong to this instruction before register-ALU retirement.
                if (microsequence.Kind == M68000CompiledMicrosequenceKind.SequentialOneExtension)
                {
                    for (var word = 0; word < 2; word++)
                    {
                        _m68000PipelineState = TopUpCompiledM68000PrefetchOne(
                            _m68000PipelineState, _compiledInstructionPreviousCycle);
                    }
                }

                _compiledM68000PipelineActive = true;
                _compiledM68000Microsequence = microsequence;
                // Beginning the successor instruction consumes any DBcc-owned
                // exception-entry barrier normally. If an interrupt had been
                // accepted, RequestInterrupt would have imported and consumed
                // this state before reaching this point.
                _m68000PipelineState = _m68000PipelineState with
                {
                    ExceptionEntryNotBeforeCycle = 0
                };
                if (microsequence.UsesClassicBusCursor)
                {
                    _classicCompiledCpuBusCycle = _m68000PipelineState.NextBusTransferCycle;
                    _classicCompiledBusSynchronized = true;
                }
            }

            return true;
        }

        private void BeginCompiledInstructionCycleFloor(long startCycle)
        {
            _compiledInstructionPreviousCycle = startCycle;
            _compiledInstructionCycleFloorActive = true;
        }

        private void FinishCompiledInstruction(IM68kInstructionBoundary boundary)
        {
            FinishCompiledM68000Pipeline();
            boundary.AfterInstruction(_compiledInstructionPreviousCycle, State.Cycles);
        }

        private void FinishPureCompiledInstruction()
        {
            FinishCompiledM68000Pipeline();
        }

        private void FinishCompiledM68000Pipeline()
            => State.Cycles = RetireM68000CompiledPipelineInstruction(State.ProgramCounter, State.Cycles);

        private long RetireM68000CompiledPipelineInstruction(uint programCounter, long cycle)
        {
            if (!_compiledM68000PipelineActive)
            {
                return cycle;
            }

            TopUpCompiledM68000PrefetchAtRetirement(
                programCounter,
                _compiledInstructionPreviousCycle,
                cycle);

            // Retirement owns every instruction fetch that was committed by
            // the compiled microsequence. Nominal opcode timing can end before
            // that transfer completes, especially when a queued fetch starts
            // at the end of the internal execution window. The fallback core
            // observes the same physical completion before exposing the next
            // instruction boundary, so compiled execution must do so too.
            cycle = Math.Max(cycle, _m68000PipelineState.RetireBusCycle);
            _m68000PipelineState = _m68000PipelineState with
            {
                RetireBusCycle = Math.Max(
                    _m68000PipelineState.RetireBusCycle,
                    cycle)
            };
            _compiledM68000PipelineActive = false;
            _compiledM68000Microsequence = default;
            return cycle;
        }

        private void CompleteCompiledShortBraMicrosequence()
        {
            State.Cycles = RetireM68000CompiledShortBra(State.ProgramCounter, State.Cycles);
            CompleteCompiledInstructionCycles(10);
        }

        private long RetireM68000CompiledShortBra(uint target, long cycle)
        {
            if (_compiledM68000PipelineActive &&
                _compiledM68000Microsequence.Kind == M68000CompiledMicrosequenceKind.TakenShortBranch)
            {
                var branchRetireCycle = Math.Max(
                    _m68000PipelineState.RetireBusCycle,
                    _compiledInstructionPreviousCycle + 10);
                var pipeline = _m68000PipelineState with
                {
                    PrefetchAddress = target,
                    PrefetchCount = 0,
                    HasPendingPrefetch = false,
                    PendingPrefetchAddressPhaseIssued = false,
                    PendingPrefetchAddress = 0,
                    PendingPrefetchEarliestCycle = 0,
                    PendingPublicationPhase = M68kInstructionFetchPublicationPhase.Required,
                    PendingRetirementFloor = long.MinValue,
                    PendingPublicationContext = default,
                    PendingVirtualRequestedCycle = 0,
                    TimingToken0 = 0,
                    TimingToken1 = 0,
                    DeferredBatchEligible0 = false,
                    DeferredBatchEligible1 = false
                };

                // SYNC(2), read target opcode, prefetch target + 2.
                pipeline = TopUpCompiledM68000PrefetchOne(
                    pipeline,
                    _compiledInstructionPreviousCycle + 2,
                    M68kInstructionFetchPublicationPhase.InterruptibleBranchTarget,
                    publicationContext: _compiledM68000PublicationContext);
                pipeline = TopUpCompiledM68000PrefetchOne(
                    pipeline,
                    _compiledInstructionPreviousCycle + 2,
                    M68kInstructionFetchPublicationPhase.InterruptibleBranchTarget,
                    publicationContext: _compiledM68000PublicationContext with
                    {
                        PredecessorToken = pipeline.TimingToken0,
                        RequiresIrcGap = pipeline.TimingToken0 != 0
                    });
                pipeline = pipeline with
                {
                    RetireBusCycle = Math.Max(pipeline.RetireBusCycle, branchRetireCycle),
                    ExceptionEntryNotBeforeCycle = Math.Max(
                        pipeline.ExceptionEntryNotBeforeCycle,
                        Math.Max(pipeline.RetireBusCycle, branchRetireCycle))
                };
                _m68000PipelineState = pipeline;
                cycle = Math.Max(cycle, pipeline.RetireBusCycle);

                _compiledM68000PipelineActive = false;
                _compiledM68000Microsequence = default;
            }

            return cycle;
        }

        private void PrepareCompiledMoveWriteMicrosequence()
        {
            if (_compiledM68000PipelineActive && _compiledM68000Microsequence.PreparesMoveWrite)
            {
                if (_compiledM68000Microsequence.PrefetchesBeforeMoveWrite)
                {
                    var pipeline = _m68000PipelineState with
                    {
                        NextBusTransferCycle = Math.Max(
                            _m68000PipelineState.NextBusTransferCycle,
                            _classicCompiledCpuBusCycle)
                    };
                    pipeline = TopUpCompiledM68000PrefetchOne(
                        pipeline,
                        _compiledInstructionPreviousCycle);
                    _m68000PipelineState = pipeline;
                    _classicCompiledCpuBusCycle = pipeline.NextBusTransferCycle;
                }

                // MOVE-to-memory performs the write before its final prefetch.
                _classicCompiledPrefetchHandled = true;
            }
        }

        private void PrepareCompiledMoveReadMicrosequence()
        {
            if (_compiledM68000PipelineActive && _compiledM68000Microsequence.PreparesMoveRead)
            {
                var pipeline = TopUpCompiledM68000PrefetchOne(
                    _m68000PipelineState,
                    _compiledInstructionPreviousCycle);
                _m68000PipelineState = pipeline;
                _classicCompiledCpuBusCycle = pipeline.NextBusTransferCycle;
            }
        }

        private void CompleteCompiledMoveMicrosequence(int cycles)
        {
            if (_compiledM68000PipelineActive && _compiledM68000Microsequence.UsesClassicBusCursor)
            {
                var pipeline = _m68000PipelineState with
                {
                    NextBusTransferCycle = Math.Max(
                        _m68000PipelineState.NextBusTransferCycle,
                        _classicCompiledCpuBusCycle)
                };
                _m68000PipelineState = pipeline;
                if (_compiledM68000Microsequence.CompletesMoveWithoutFinalPrefetch)
                {
                    // Destination predecrement performs its sole prefetch before the write.
                }
                else if (_compiledM68000Microsequence.UsesPendingAwareMoveRetirement)
                {
                    TopUpCompiledM68000PrefetchAtRetirement(
                        State.ProgramCounter,
                        _compiledInstructionPreviousCycle,
                        _compiledInstructionPreviousCycle + cycles);
                }
                else
                {
                    _m68000PipelineState = TopUpCompiledM68000PrefetchOne(
                        _m68000PipelineState,
                        _compiledInstructionPreviousCycle);
                    if (_compiledM68000Microsequence.MoveFinalPrefetchCount > 1)
                    {
                        _m68000PipelineState = TopUpCompiledM68000PrefetchOne(
                            _m68000PipelineState,
                            _compiledInstructionPreviousCycle);
                    }
                }

				// A compiled MOVE may finish its architectural work before the final
				// instruction fetch has completed. That transfer is already committed
				// to the physical bus, so retirement must observe the same completion
				// barrier as the accurate interpreter before classic timing is closed.
				State.Cycles = Math.Max(
					State.Cycles,
					_m68000PipelineState.RetireBusCycle);
                _classicCompiledPrefetchHandled = true;
                _classicCompiledTimingActive = false;
                _compiledM68000PipelineActive = false;
                _compiledM68000Microsequence = default;
            }

            CompleteCompiledInstructionCycles(cycles);
        }

        private bool TryConsumeCompiledM68000Instruction(
            uint programCounter,
            ushort expectedOpcode,
            int extensionCount,
            ushort expectedExtension0,
            ref long cycle)
        {
            var pipeline = _m68000PipelineState;
            if (!TryConsumeCompiledM68000QueuedWord(
                    ref pipeline,
                    programCounter,
                    expectedOpcode,
                    out var readyCycle))
            {
                return false;
            }

            var extensionReadyCycle = 0L;
            if (extensionCount != 0 &&
                !TryConsumeCompiledM68000QueuedWord(
                    ref pipeline,
                    unchecked(programCounter + 2),
                    expectedExtension0,
                    out extensionReadyCycle))
            {
                return false;
            }

            if (extensionCount != 0)
            {
                readyCycle = Math.Max(readyCycle, extensionReadyCycle);
            }

            cycle = Math.Max(cycle, readyCycle);

            _m68000PipelineState = pipeline;
            return true;
        }

        private static bool TryConsumeCompiledM68000QueuedWord(
            ref M68000PipelineState pipeline,
            uint address,
            ushort expectedWord,
            out long readyCycle)
        {
            if (pipeline.PrefetchCount == 0 ||
                pipeline.PrefetchAddress != address ||
                pipeline.Word0 != expectedWord)
            {
                readyCycle = 0;
                return false;
            }

            readyCycle = pipeline.ReadyCycle0;
            pipeline = pipeline.PrefetchCount > 1
                ? pipeline with
                {
                    PrefetchAddress = unchecked(address + 2),
                    Word0 = pipeline.Word1,
                    ReadyCycle0 = pipeline.ReadyCycle1,
                    TimingToken0 = pipeline.TimingToken1,
                    DeferredBatchEligible0 = pipeline.DeferredBatchEligible1,
                    PrefetchCount = 1,
                    TimingToken1 = 0,
                    DeferredBatchEligible1 = false
                }
                : pipeline with
                {
                    PrefetchAddress = unchecked(address + 2),
                    PrefetchCount = 0,
                    TimingToken0 = 0,
                    TimingToken1 = 0,
                    DeferredBatchEligible0 = false,
                    DeferredBatchEligible1 = false
                };
            return true;
        }

        private M68000PipelineState TopUpCompiledM68000PrefetchOne(
            M68000PipelineState pipeline,
            long instructionStartCycle,
            M68kInstructionFetchPublicationPhase publicationPhase =
                M68kInstructionFetchPublicationPhase.Required,
            long retirementFloor = long.MinValue,
            M68kInstructionFetchPublicationContext publicationContext = default,
            bool commitPendingSuccessor = false)
        {
            if (pipeline.PrefetchCount >= 2)
            {
                return pipeline;
            }

            var slot = pipeline.PrefetchCount;
            var address = unchecked(pipeline.PrefetchAddress + (uint)(slot * 2));
            if (pipeline.HasPendingPrefetch)
            {
                publicationPhase = commitPendingSuccessor &&
                    pipeline.PendingPublicationPhase ==
                        M68kInstructionFetchPublicationPhase.CancellableSuccessor
                            ? publicationPhase
                            : pipeline.PendingPublicationPhase;
                retirementFloor = pipeline.PendingRetirementFloor;
                publicationContext = pipeline.PendingPublicationContext;
            }
            var busCycleStart =
                instructionStartCycle + (_m68000BusCycleTiming?.M68000BusCycleStartDelay ?? 0);
            var cycle = pipeline.HasPendingPrefetch
                ? Math.Max(
                    Math.Max(pipeline.NextBusTransferCycle, pipeline.PendingPrefetchEarliestCycle),
                    busCycleStart)
                : Math.Max(pipeline.NextBusTransferCycle, busCycleStart);
            var requestedCycle = cycle;
            var deferredBatchEligible = false;
            ushort value;
            if (_instructionFetchWindowBus != null &&
                (_instructionFetchWindow.ContainsWord(address) ||
                    (_instructionFetchWindowBus.TryGetInstructionFetchWindow(
                        address,
                        out _instructionFetchWindow) &&
                     _instructionFetchWindow.ContainsWord(address))))
            {
                value = _instructionFetchWindowBus.ReadInstructionFetchWindowWord(
                    in _instructionFetchWindow,
                    address,
                    ref cycle,
                    publicationPhase,
                    retirementFloor,
                    in publicationContext);
                deferredBatchEligible =
                    _deferredCpuInstructionTiming?
                        .IsDeferredCpuBusBatchEligibleInstructionFetchWindow(
                            in _instructionFetchWindow) == true;
            }
            else
            {
                value = _bus.ReadWord(address, ref cycle, M68kBusAccessKind.CpuInstructionFetch);
            }
            var timing = _m68000BusCycleTiming?.GetM68000BusAccessTiming(
                address,
                M68kOperandSize.Word,
                M68kBusAccessKind.CpuInstructionFetch,
                isWrite: false,
                requestedCycle,
                cycle) ?? new M68000BusAccessTiming(cycle, cycle);

            pipeline = pipeline with
            {
                NextBusTransferCycle = timing.NextBusCycle,
                LastBusReadyCycle = timing.ReadyCycle,
                RetireBusCycle = Math.Max(pipeline.RetireBusCycle, timing.ReadyCycle),
                HasPendingPrefetch = false,
                PendingPrefetchAddressPhaseIssued = false,
                PendingPrefetchAddress = 0,
                PendingPrefetchEarliestCycle = 0,
                PendingPublicationPhase = M68kInstructionFetchPublicationPhase.Required,
                PendingRetirementFloor = long.MinValue,
                PendingPublicationContext = default,
                PendingVirtualRequestedCycle = 0,
                PrefetchCount = slot + 1
            };
            var timingToken = _deferredCpuInstructionTiming?
                .CaptureDeferredCpuInstructionFetchTimingToken() ?? 0;
            return slot == 0
                ? pipeline with
                {
                    Word0 = value,
                    ReadyCycle0 = timing.ReadyCycle,
                    TimingToken0 = timingToken,
                    DeferredBatchEligible0 = deferredBatchEligible
                }
                : pipeline with
                {
                    Word1 = value,
                    ReadyCycle1 = timing.ReadyCycle,
                    TimingToken1 = timingToken,
                    DeferredBatchEligible1 = deferredBatchEligible
                };
        }

        private void TopUpCompiledM68000PrefetchAtRetirement(uint programCounter, long instructionStartCycle, long instructionFloor)
        {
            var pipeline = _m68000PipelineState;
            if ((programCounter & 1) != 0)
            {
                return;
            }

            if (pipeline.PrefetchCount == 0)
            {
                pipeline = pipeline with { PrefetchAddress = programCounter };
            }

            if (pipeline.PrefetchAddress != programCounter)
            {
                _m68000PipelineState = pipeline;
                return;
            }

            while (pipeline.PrefetchCount < 2)
            {
				var busCycleStartDelay =
					_m68000BusCycleTiming?.M68000BusCycleStartDelay ?? 0;
                var earliestCycle = pipeline.HasPendingPrefetch
                    ? Math.Max(pipeline.PendingPrefetchEarliestCycle, pipeline.NextBusTransferCycle)
                    : Math.Max(
                        instructionStartCycle + busCycleStartDelay,
                        pipeline.NextBusTransferCycle);
                // As in scalar retirement, only an issued address phase can commit
                // a successor fetch whose completion crosses the instruction floor.
                if (!pipeline.PendingPrefetchAddressPhaseIssued && earliestCycle + 2 > instructionFloor)
                {
                    if (!pipeline.HasPendingPrefetch)
                    {
                        pipeline = pipeline with
                        {
                            HasPendingPrefetch = true,
                            PendingPrefetchAddress = unchecked(
                                pipeline.PrefetchAddress + (uint)(pipeline.PrefetchCount * 2)),
                            PendingPrefetchEarliestCycle = earliestCycle,
                            PendingPublicationPhase =
                                M68kInstructionFetchPublicationPhase.CancellableSuccessor,
                            PendingRetirementFloor = instructionFloor,
                            PendingPublicationContext = _compiledM68000PublicationContext,
                            PendingVirtualRequestedCycle = earliestCycle
                        };
                    }
                    break;
                }

                pipeline = TopUpCompiledM68000PrefetchOne(
                    pipeline,
                    instructionStartCycle,
                    M68kInstructionFetchPublicationPhase.RetirementQueue,
                    instructionFloor,
                    _compiledM68000PublicationContext,
                    commitPendingSuccessor: true);
            }

            _m68000PipelineState = pipeline;
        }

        private void InvalidateSource(uint programCounter)
        {
            State.ProgramCounter = Normalize(programCounter);
            State.Cycles = _compiledInstructionPreviousCycle;
            _compiledInstructionCycleFloorActive = false;
            _fallbackFetchSynchronized = false;
            _counters.Invalidations++;
            _counters.SelfModifiedCodeExits++;
            RemoveTrace(Normalize(programCounter));
        }

        private void InvalidateWrittenCodeRange(uint address, int byteCount)
        {
            if (byteCount <= 0)
            {
                return;
            }

            if (_cacheFlushOnlyInvalidation)
            {
                if (InstructionCacheEnabled)
                    return;
                _uncachedCodeChanged = true;
                _guardedBatchMustExit = true;
                _fallbackFetchSynchronized = false;
            }

            // Executable overlays replace bytes outside the emulated CPU bus. Any
            // imported M68000 queue may still contain the superseded opcode even
            // after its compiled trace is removed, so require a fresh fetch handoff.
            if (_cpuModel == M68kJitCpuModel.M68000)
            {
                _m68000PipelineStateValid = false;
                _fallbackFetchSynchronized = false;
            }

            address = Normalize(address);
            RemoveV2HandoffBlockCacheEntriesForWrittenRange(address, byteCount);
            if (_traces.Count == 0)
            {
                return;
            }

            HashSet<uint>? rootsToRemove = null;
            var remaining = byteCount;
            var current = address;
            while (remaining > 0)
            {
                if (_traceRootsByPage.TryGetValue(GetCodePageKey(current), out var roots))
                {
                    foreach (var root in roots)
                    {
                        if (!_traces.TryGetValue(root, out var trace) ||
                            !RangesOverlap(trace.CodeStart, trace.ByteLength, address, byteCount))
                        {
                            continue;
                        }

                        rootsToRemove ??= new HashSet<uint>();
                        rootsToRemove.Add(root);
                    }
                }

                var step = Math.Min(remaining, CodeGenerationPageSize - ((int)current & (CodeGenerationPageSize - 1)));
                remaining -= step;
                current = Normalize(current + (uint)step);
            }

            if (rootsToRemove != null)
            {
                foreach (var root in rootsToRemove)
                {
                    if (RemoveTrace(root))
                    {
                        _counters.Invalidations++;
                    }
                }
            }
        }

        private void RemoveV2HandoffBlockCacheEntriesForWrittenRange(uint address, int byteCount)
        {
            if (_v2HandoffBlockCache.Count == 0)
            {
                return;
            }

            List<ulong>? keysToRemove = null;
            foreach (var key in _v2HandoffBlockCache.Keys)
            {
                DecodeV2HandoffCacheKey(key, out var source, out var target);
                if (!RangesOverlap(source, 2, address, byteCount) &&
                    !RangesOverlap(target, 2, address, byteCount))
                {
                    continue;
                }

                keysToRemove ??= new List<ulong>();
                keysToRemove.Add(key);
            }

            if (keysToRemove == null)
            {
                return;
            }

            foreach (var key in keysToRemove)
            {
                _v2HandoffBlockCache.Remove(key);
            }
        }

        private bool ExecuteCompiledDecodedOperation(
            int operationValue,
            int sizeValue,
            int sourceKindValue,
            int sourceRegister,
            uint sourceExtensionAddress,
            ushort sourceExtension0,
            ushort sourceExtension1,
            uint sourceImmediate,
            int destinationKindValue,
            int destinationRegister,
            uint destinationExtensionAddress,
            ushort destinationExtension0,
            ushort destinationExtension1,
            uint destinationImmediate,
            int register,
            int quickValue,
            int condition,
            int displacement,
            int variant,
            ushort registerMask,
            uint branchBase)
        {
            var operation = (M68kJitOperation)operationValue;
            var size = (M68kOperandSize)sizeValue;
            var source = new M68kDecodedEa(
                (M68kJitEaKind)sourceKindValue,
                sourceRegister,
                sourceExtensionAddress,
                sourceExtension0,
                sourceExtension1,
                sourceImmediate);
            var destination = new M68kDecodedEa(
                (M68kJitEaKind)destinationKindValue,
                destinationRegister,
                destinationExtensionAddress,
                destinationExtension0,
                destinationExtension1,
                destinationImmediate);

            switch (operation)
            {
                case M68kJitOperation.Nop:
                    AddCycles(4);
                    return true;
                case M68kJitOperation.Moveq:
                    State.D[register] = unchecked((uint)quickValue);
                    SetLogicFlags(State.D[register], M68kOperandSize.Long);
                    AddCycles(4);
                    return true;
                case M68kJitOperation.Move:
                    return ExecuteMove(source, destination, size);
                case M68kJitOperation.Movea:
                    return ExecuteMovea(source, destination.Register, size);
                case M68kJitOperation.Lea:
                    SetAddressRegister(register, ResolveEaAddress(source, size, applySideEffects: false));
                    AddCycles(GetLeaCyclesForTiming(source));
                    return true;
                case M68kJitOperation.Tst:
                    SetLogicFlags(ReadEaValue(source, size), size);
                    AddCycles(GetUnaryCyclesForTiming(M68kJitOperation.Tst, source, size));
                    return true;
                case M68kJitOperation.Clr:
                    WriteEaValue(destination, size, 0);
                    SetLogicFlags(0, size);
                    AddCycles(GetUnaryCyclesForTiming(M68kJitOperation.Clr, destination, size));
                    return true;
                case M68kJitOperation.Neg:
                    ExecuteNeg(destination, size);
                    return true;
                case M68kJitOperation.Negx:
                    ExecuteNegx(destination, size);
                    return true;
                case M68kJitOperation.Not:
                    ExecuteNot(destination, size);
                    return true;
                case M68kJitOperation.Cmp:
                    _ = Subtract(State.D[register], ReadEaValue(source, size), size, setExtend: false);
                    AddCycles(GetCompareCyclesForTiming(source, size));
                    return true;
                case M68kJitOperation.Cmpi:
                    _ = Subtract(ReadEaValue(destination, size), source.Immediate, size, setExtend: false);
                    AddCycles(GetCmpiCyclesForTiming(destination, size));
                    return true;
                case M68kJitOperation.Cmpa:
                    ExecuteAddressArithmetic(compareOnly: true, add: false, source, register, size);
                    return true;
                case M68kJitOperation.Cmpm:
                    ExecuteCmpm(source, destination, size);
                    return true;
                case M68kJitOperation.Add:
                    return variant == 2
                        ? ExecuteAddressArithmetic(compareOnly: false, add: true, source, register, size)
                        : ExecuteBinaryArithmetic(add: true, logical: false, source, destination, register, size, registerToEa: variant != 0);
                case M68kJitOperation.Addi:
                    return ExecuteImmediateArithmetic(add: true, logicalOperation: 0, source.Immediate, destination, size);
                case M68kJitOperation.Addq:
                    return ExecuteQuickArithmetic(add: true, quickValue, destination, size);
                case M68kJitOperation.Sub:
                    return variant == 2
                        ? ExecuteAddressArithmetic(compareOnly: false, add: false, source, register, size)
                        : ExecuteBinaryArithmetic(add: false, logical: false, source, destination, register, size, registerToEa: variant != 0);
                case M68kJitOperation.Subi:
                    return ExecuteImmediateArithmetic(add: false, logicalOperation: 0, source.Immediate, destination, size);
                case M68kJitOperation.Subq:
                    return ExecuteQuickArithmetic(add: false, quickValue, destination, size);
                case M68kJitOperation.Abcd:
                    ExecuteBcdArithmetic(source, destination, subtract: false);
                    return true;
                case M68kJitOperation.Sbcd:
                    ExecuteBcdArithmetic(source, destination, subtract: true);
                    return true;
                case M68kJitOperation.Nbcd:
                    ExecuteNbcd(destination);
                    return true;
                case M68kJitOperation.And:
                    return ExecuteBinaryLogical(0, source, destination, register, size, registerToEa: variant != 0);
                case M68kJitOperation.Andi:
                    return ExecuteImmediateArithmetic(add: false, logicalOperation: 1, source.Immediate, destination, size);
                case M68kJitOperation.Or:
                    return ExecuteBinaryLogical(1, source, destination, register, size, registerToEa: variant != 0);
                case M68kJitOperation.Ori:
                    return ExecuteImmediateArithmetic(add: false, logicalOperation: 2, source.Immediate, destination, size);
                case M68kJitOperation.Eor:
                    return ExecuteBinaryLogical(2, source, destination, register, size, registerToEa: true);
                case M68kJitOperation.Eori:
                    return ExecuteImmediateArithmetic(add: false, logicalOperation: 3, source.Immediate, destination, size);
                case M68kJitOperation.Bra:
                    State.ProgramCounter = Normalize(branchBase + unchecked((uint)displacement));
                    AddCycles(10);
                    return true;
                case M68kJitOperation.Bcc:
                    if (CheckCondition(condition))
                    {
                        State.ProgramCounter = Normalize(branchBase + unchecked((uint)displacement));
                        AddCycles(10);
                    }
                    else
                    {
                        AddCycles(8);
                    }

                    return true;
                case M68kJitOperation.Bsr:
                    var callTarget = Normalize(branchBase + unchecked((uint)displacement));
                    PushBranchReturnAddress(State.ProgramCounter, callTarget);
                    State.ProgramCounter = callTarget;
                    AddCycles(18);
                    return true;
                case M68kJitOperation.Dbcc:
                    return ExecuteDbcc(register, condition, branchBase, displacement);
                case M68kJitOperation.Jmp:
                    return ExecuteJump(source, link: false);
                case M68kJitOperation.Jsr:
                    return ExecuteJump(source, link: true);
                case M68kJitOperation.Rts:
                    State.ProgramCounter = PullLong();
                    AddCycles(16);
                    return true;
                case M68kJitOperation.Movem:
                    ExecuteMovem(source, size, registerMask, memoryToRegisters: variant != 0);
                    return true;
                case M68kJitOperation.Movep:
                    ExecuteMovep(source, destination, size, registerToMemory: variant != 0);
                    return true;
                case M68kJitOperation.ExtWord:
                    ExecuteExt(register, M68kOperandSize.Word);
                    return true;
                case M68kJitOperation.ExtLong:
                    ExecuteExt(register, M68kOperandSize.Long);
                    return true;
                case M68kJitOperation.Swap:
                    ExecuteSwap(register);
                    return true;
                case M68kJitOperation.Exg:
                    ExecuteExchange(register, quickValue, variant);
                    return true;
                case M68kJitOperation.Mulu:
                    ExecuteMultiply(source, register, signed: false);
                    return true;
                case M68kJitOperation.Muls:
                    ExecuteMultiply(source, register, signed: true);
                    return true;
                case M68kJitOperation.Divu:
                    ExecuteDivide(source, register, signed: false);
                    return true;
                case M68kJitOperation.Divs:
                    ExecuteDivide(source, register, signed: true);
                    return true;
                case M68kJitOperation.ShiftRegister:
                    ExecuteRegisterShift(register, quickValue, variant, size);
                    return true;
                case M68kJitOperation.BitImmediate:
                    ExecuteBitOperation(destination, quickValue, variant, size, immediateBit: true);
                    return true;
                case M68kJitOperation.BitDynamic:
                    ExecuteBitOperation(destination, (int)State.D[register], variant, size, immediateBit: false);
                    return true;
                case M68kJitOperation.OriToCcr:
                case M68kJitOperation.OriToSr:
                case M68kJitOperation.AndiToCcr:
                case M68kJitOperation.AndiToSr:
                case M68kJitOperation.EoriToCcr:
                case M68kJitOperation.EoriToSr:
                    ExecuteCompiledStatusImmediate(operationValue, source.Immediate);
                    return true;
                case M68kJitOperation.MoveToCcr:
                case M68kJitOperation.MoveToSr:
                    return ExecuteCompiledMoveToStatus(
                        operationValue,
                        (int)source.Kind,
                        source.Register,
                        source.ExtensionAddress,
                        source.Extension0,
                        source.Extension1,
                        source.Immediate);
                case M68kJitOperation.Pea:
                    ExecuteCompiledPea(
                        (int)source.Kind,
                        source.Register,
                        source.ExtensionAddress,
                        source.Extension0,
                        source.Extension1);
                    return true;
                case M68kJitOperation.M68040Move16:
                    return ExecuteCompiledM68040Move16(State.LastInstructionProgramCounter, register, quickValue);
                case M68kJitOperation.M68040Fpu:
                    return ExecuteCompiledM68040Fpu(
                        variant,
                        (int)source.Kind,
                        source.Register,
                        source.ExtensionAddress,
                        source.Extension0,
                        source.Extension1,
                        source.Immediate,
                        (int)destination.Kind,
                        destination.Register,
                        destination.ExtensionAddress,
                        destination.Extension0,
                        destination.Extension1,
                        destination.Immediate,
                        register,
                        quickValue,
                        condition,
                        displacement,
                        registerMask);
                case M68kJitOperation.M68040Fallback:
                    return ExecuteCompiledM68040Fallback(source.Immediate);
                default:
                    State.ProgramCounter = State.LastInstructionProgramCounter;
                    State.Cycles = _compiledInstructionPreviousCycle;
                    _compiledInstructionCycleFloorActive = false;
                    _counters.UnsupportedOpcode++;
                    return false;
            }
        }

        private bool ExecuteCompiledM68040FpuRegister(
            int sourceRegister,
            int destinationRegister,
            int opmode,
            ushort command)
        {
            if (_cpuModel != M68kJitCpuModel.M68040)
            {
                return false;
            }

            var fpu = BeginCompiledM68040FpuRegister(
                sourceRegister,
                destinationRegister,
                out var source,
                out var previousDestination);
            var execution = M68040FpuHelpers.ApplyRegisterOperation(
                fpu,
                destinationRegister,
                opmode,
                source);
            return CompleteCompiledM68040FpuRegister(
                fpu,
                command,
                source,
                previousDestination,
                execution);
        }

        private bool TryExecuteCompiledM68040FpuMoveRegisterFast(
            int sourceRegister, int destinationRegister, int opmode, uint instructionPc)
        {
            var fpu = State.M68040Fpu;
            var source = fpu.FP[sourceRegister];
            return CompleteCompiledM68040FpuRegisterFast(
                fpu,
                instructionPc,
                M68040FpuHelpers.TryApplyRegisterMoveCanonical(fpu, destinationRegister, opmode, source));
        }

        private bool TryExecuteCompiledM68040FpuSquareRootRegisterFast(
            int sourceRegister, int destinationRegister, int opmode, uint instructionPc)
        {
            var fpu = State.M68040Fpu;
            var source = fpu.FP[sourceRegister];
            return CompleteCompiledM68040FpuRegisterFast(
                fpu,
                instructionPc,
                M68040FpuHelpers.TryApplyRegisterSquareRootCanonical(fpu, destinationRegister, opmode, source));
        }

        private bool TryExecuteCompiledM68040FpuAbsoluteRegisterFast(
            int sourceRegister, int destinationRegister, int opmode, uint instructionPc)
        {
            var fpu = State.M68040Fpu;
            var source = fpu.FP[sourceRegister];
            return CompleteCompiledM68040FpuRegisterFast(
                fpu,
                instructionPc,
                M68040FpuHelpers.TryApplyRegisterAbsoluteCanonical(fpu, destinationRegister, opmode, source));
        }

        private bool TryExecuteCompiledM68040FpuNegateRegisterFast(
            int sourceRegister, int destinationRegister, int opmode, uint instructionPc)
        {
            var fpu = State.M68040Fpu;
            var source = fpu.FP[sourceRegister];
            return CompleteCompiledM68040FpuRegisterFast(
                fpu,
                instructionPc,
                M68040FpuHelpers.TryApplyRegisterNegateCanonical(fpu, destinationRegister, opmode, source));
        }

        private bool TryExecuteCompiledM68040FpuDivideRegisterFast(
            int sourceRegister, int destinationRegister, int opmode, uint instructionPc)
        {
            var fpu = State.M68040Fpu;
            var source = fpu.FP[sourceRegister];
            var destination = sourceRegister == destinationRegister ? source : fpu.FP[destinationRegister];
            return CompleteCompiledM68040FpuRegisterFast(
                fpu,
                instructionPc,
                M68040FpuHelpers.TryApplyRegisterDivideCanonical(fpu, destinationRegister, opmode, source, destination));
        }

        private bool TryExecuteCompiledM68040FpuAddRegisterFast(
            int sourceRegister, int destinationRegister, int opmode, uint instructionPc)
        {
            var fpu = State.M68040Fpu;
            var source = fpu.FP[sourceRegister];
            var destination = sourceRegister == destinationRegister ? source : fpu.FP[destinationRegister];
            return CompleteCompiledM68040FpuRegisterFast(
                fpu,
                instructionPc,
                M68040FpuHelpers.TryApplyRegisterAddCanonical(fpu, destinationRegister, opmode, source, destination));
        }

        private bool TryExecuteCompiledM68040FpuMultiplyRegisterFast(
            int sourceRegister, int destinationRegister, int opmode, uint instructionPc)
        {
            var fpu = State.M68040Fpu;
            var source = fpu.FP[sourceRegister];
            var destination = sourceRegister == destinationRegister ? source : fpu.FP[destinationRegister];
            return CompleteCompiledM68040FpuRegisterFast(
                fpu,
                instructionPc,
                M68040FpuHelpers.TryApplyRegisterMultiplyCanonical(fpu, destinationRegister, opmode, source, destination));
        }

        private bool TryExecuteCompiledM68040FpuSubtractRegisterFast(
            int sourceRegister, int destinationRegister, int opmode, uint instructionPc)
        {
            var fpu = State.M68040Fpu;
            var source = fpu.FP[sourceRegister];
            var destination = sourceRegister == destinationRegister ? source : fpu.FP[destinationRegister];
            return CompleteCompiledM68040FpuRegisterFast(
                fpu,
                instructionPc,
                M68040FpuHelpers.TryApplyRegisterSubtractCanonical(fpu, destinationRegister, opmode, source, destination));
        }

        private bool TryExecuteCompiledM68040FpuCompareRegisterFast(
            int sourceRegister, int destinationRegister, int opmode, uint instructionPc)
        {
            _ = opmode;
            var fpu = State.M68040Fpu;
            var source = fpu.FP[sourceRegister];
            var destination = sourceRegister == destinationRegister
                ? source
                : fpu.FP[destinationRegister];
            return CompleteCompiledM68040FpuRegisterFast(
                fpu,
                instructionPc,
                M68040FpuHelpers.TryApplyRegisterCompareCanonical(fpu, source, destination));
        }

        private bool TryExecuteCompiledM68040FpuTestRegisterFast(
            int sourceRegister, int destinationRegister, int opmode, uint instructionPc)
        {
            _ = destinationRegister;
            _ = opmode;
            var fpu = State.M68040Fpu;
            var source = fpu.FP[sourceRegister];
            return CompleteCompiledM68040FpuRegisterFast(
                fpu,
                instructionPc,
                M68040FpuHelpers.TryApplyRegisterTestCanonical(fpu, source));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CompleteCompiledM68040FpuRegisterFast(
            M68040FpuState fpu,
            uint instructionPc,
            bool success)
        {
            if (!success)
            {
                return false;
            }

            fpu.Fpiar = instructionPc;
            _counters.NativeM68040FpuIlInstructions++;
            return true;
        }

        private bool ExecuteCompiledM68040FpuMoveRegister(
            int sourceRegister,
            int destinationRegister,
            int opmode,
            ushort command)
        {
            var fpu = BeginCompiledM68040FpuRegister(sourceRegister, destinationRegister, out var source, out var previous);
            var execution = M68040FpuHelpers.ApplyRegisterMove(fpu, destinationRegister, opmode, source, previous);
            return CompleteCompiledM68040FpuRegister(fpu, command, source, previous, execution);
        }

        private bool ExecuteCompiledM68040FpuSquareRootRegister(
            int sourceRegister,
            int destinationRegister,
            int opmode,
            ushort command)
        {
            var fpu = BeginCompiledM68040FpuRegister(sourceRegister, destinationRegister, out var source, out var previous);
            var execution = M68040FpuHelpers.ApplyRegisterSquareRoot(fpu, destinationRegister, opmode, source, previous);
            return CompleteCompiledM68040FpuRegister(fpu, command, source, previous, execution);
        }

        private bool ExecuteCompiledM68040FpuAbsoluteRegister(
            int sourceRegister,
            int destinationRegister,
            int opmode,
            ushort command)
        {
            var fpu = BeginCompiledM68040FpuRegister(sourceRegister, destinationRegister, out var source, out var previous);
            var execution = M68040FpuHelpers.ApplyRegisterAbsolute(fpu, destinationRegister, opmode, source, previous);
            return CompleteCompiledM68040FpuRegister(fpu, command, source, previous, execution);
        }

        private bool ExecuteCompiledM68040FpuNegateRegister(
            int sourceRegister,
            int destinationRegister,
            int opmode,
            ushort command)
        {
            var fpu = BeginCompiledM68040FpuRegister(sourceRegister, destinationRegister, out var source, out var previous);
            var execution = M68040FpuHelpers.ApplyRegisterNegate(fpu, destinationRegister, opmode, source, previous);
            return CompleteCompiledM68040FpuRegister(fpu, command, source, previous, execution);
        }

        private bool ExecuteCompiledM68040FpuDivideRegister(
            int sourceRegister,
            int destinationRegister,
            int opmode,
            ushort command)
        {
            var fpu = BeginCompiledM68040FpuRegister(sourceRegister, destinationRegister, out var source, out var previous);
            var execution = M68040FpuHelpers.ApplyRegisterDivide(fpu, destinationRegister, opmode, source, previous);
            return CompleteCompiledM68040FpuRegister(fpu, command, source, previous, execution);
        }

        private bool ExecuteCompiledM68040FpuAddRegister(
            int sourceRegister,
            int destinationRegister,
            int opmode,
            ushort command)
        {
            var fpu = BeginCompiledM68040FpuRegister(sourceRegister, destinationRegister, out var source, out var previous);
            var execution = M68040FpuHelpers.ApplyRegisterAdd(fpu, destinationRegister, opmode, source, previous);
            return CompleteCompiledM68040FpuRegister(fpu, command, source, previous, execution);
        }

        private bool ExecuteCompiledM68040FpuMultiplyRegister(
            int sourceRegister,
            int destinationRegister,
            int opmode,
            ushort command)
        {
            var fpu = BeginCompiledM68040FpuRegister(sourceRegister, destinationRegister, out var source, out var previous);
            var execution = M68040FpuHelpers.ApplyRegisterMultiply(fpu, destinationRegister, opmode, source, previous);
            return CompleteCompiledM68040FpuRegister(fpu, command, source, previous, execution);
        }

        private bool ExecuteCompiledM68040FpuSubtractRegister(
            int sourceRegister,
            int destinationRegister,
            int opmode,
            ushort command)
        {
            var fpu = BeginCompiledM68040FpuRegister(sourceRegister, destinationRegister, out var source, out var previous);
            var execution = M68040FpuHelpers.ApplyRegisterSubtract(fpu, destinationRegister, opmode, source, previous);
            return CompleteCompiledM68040FpuRegister(fpu, command, source, previous, execution);
        }

        private bool ExecuteCompiledM68040FpuCompareRegister(
            int sourceRegister,
            int destinationRegister,
            int opmode,
            ushort command)
        {
            var fpu = BeginCompiledM68040FpuRegister(sourceRegister, destinationRegister, out var source, out var previous);
            var execution = M68040FpuHelpers.ApplyRegisterCompare(fpu, destinationRegister, opmode, source, previous);
            return CompleteCompiledM68040FpuRegister(fpu, command, source, previous, execution);
        }

        private bool ExecuteCompiledM68040FpuTestRegister(
            int sourceRegister,
            int destinationRegister,
            int opmode,
            ushort command)
        {
            var fpu = BeginCompiledM68040FpuRegister(sourceRegister, destinationRegister, out var source, out var previous);
            var execution = M68040FpuHelpers.ApplyRegisterTest(fpu, destinationRegister, opmode, source, previous);
            return CompleteCompiledM68040FpuRegister(fpu, command, source, previous, execution);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private M68040FpuState BeginCompiledM68040FpuRegister(
            int sourceRegister,
            int destinationRegister,
            out ExtF80 source,
            out ExtF80 previousDestination)
        {
            _counters.NativeM68040FpuIlInstructions++;
            var fpu = State.M68040Fpu;
            fpu.Fpiar = State.LastInstructionProgramCounter;
            source = fpu.FP[sourceRegister];
            previousDestination = fpu.FP[destinationRegister];
            return fpu;
        }

        private bool CompleteCompiledM68040FpuRegister(
            M68040FpuState fpu,
            ushort command,
            ExtF80 source,
            ExtF80 previousDestination,
            M68040FpuExecutionResult execution)
        {
            if (!execution.Supported)
            {
                _compiledM68040FpuExceptionPending = true;
                RaiseM68040Format0Exception(11, State.LastInstructionProgramCounter, 34);
                return true;
            }

            if (execution.ExceptionVector != 0)
            {
                _compiledM68040FpuExceptionPending = true;
                if (execution.ExceptionStage == M68040FpuExceptionStage.PreInstruction)
                {
                    fpu.PrepareUnsupportedData(
                        command,
                        0,
                        source,
                        previousDestination,
                        postInstruction: false);
                    RaiseM68040Format0Exception(
                        execution.ExceptionVector,
                        State.LastInstructionProgramCounter,
                        34);
                    return true;
                }

                fpu.PrepareArithmeticException(
                    execution.ExceptionVector,
                    command,
                    0,
                    source,
                    previousDestination);
                RaiseM68040FpuFormat3Exception(
                    execution.ExceptionVector,
                    State.ProgramCounter,
                    0,
                    34);
                return true;
            }

            AddCycles(4);
            return true;
        }

        private bool ExecuteCompiledM68040Fpu(
            int kindValue,
            int sourceKindValue,
            int sourceRegister,
            uint sourceExtensionAddress,
            ushort sourceExtension0,
            ushort sourceExtension1,
            uint sourceImmediate,
            int destinationKindValue,
            int destinationRegister,
            uint destinationExtensionAddress,
            ushort destinationExtension0,
            ushort destinationExtension1,
            uint destinationImmediate,
            int register,
            int quickValue,
            int condition,
            int displacement,
            ushort registerMask)
        {
            if (_cpuModel != M68kJitCpuModel.M68040)
            {
                return false;
            }

            var kind = (M68040FpuJitKind)kindValue;
            var source = new M68kDecodedEa(
                (M68kJitEaKind)sourceKindValue,
                sourceRegister,
                sourceExtensionAddress,
                sourceExtension0,
                sourceExtension1,
                sourceImmediate);
            var destination = new M68kDecodedEa(
                (M68kJitEaKind)destinationKindValue,
                destinationRegister,
                destinationExtensionAddress,
                destinationExtension0,
                destinationExtension1,
                destinationImmediate);

            _counters.NativeM68040FpuIlInstructions++;
            switch (kind)
            {
                case M68040FpuJitKind.MoveToControl:
                    State.M68040Fpu.MarkInstructionExecuted();
                    ExecuteCompiledM68040FmoveControl(register, registerMask, toControl: true, addressRegister: quickValue == 1);
                    AddCycles(4);
                    return true;
                case M68040FpuJitKind.MoveFromControl:
                    State.M68040Fpu.MarkInstructionExecuted();
                    ExecuteCompiledM68040FmoveControl(register, registerMask, toControl: false, addressRegister: quickValue == 1);
                    AddCycles(4);
                    return true;
                case M68040FpuJitKind.MoveToEa:
                {
                    var fpu = State.M68040Fpu;
                    var sourceValue = fpu.FP[register];
                    var previousFpsr = fpu.Fpsr;
                    var originalAddressRegister = State.A[destination.Register];
                    uint effectiveAddress;
                    int moveException;
                    try
                    {
                        moveException = WriteM68040FpuEa(destination, registerMask, sourceValue, out effectiveAddress);
                    }
                    catch (M68040MmuFaultException ex) when (!ex.Fault.CompletedNormalWrite)
                    {
                        fpu.Fpsr = previousFpsr;
                        if (destination.Kind is M68kJitEaKind.AddressPredecrement or M68kJitEaKind.AddressPostincrement)
                            SetAddressRegister(destination.Register, originalAddressRegister);
                        ex.RetainLongwordWriteback();
                        throw;
                    }

                    fpu.RecordMoveOut(State.LastInstructionProgramCounter);
                    if (moveException != 0)
                    {
                        if (moveException == 55)
                        {
                            State.M68040Fpu.PrepareUnsupportedData(
                                registerMask,
                                effectiveAddress,
                                sourceValue,
                                sourceValue,
                                postInstruction: true);
                        }
                        else
                        {
                            State.M68040Fpu.PrepareMoveOutException(
                                moveException,
                                registerMask,
                                effectiveAddress,
                                sourceValue);
                        }

                        RaiseM68040FpuFormat3Exception(
                            moveException,
                            State.ProgramCounter,
                            effectiveAddress,
                            34);
                        return true;
                    }

                    AddCycles(4);
                    return true;
                }
                case M68040FpuJitKind.Operation:
                {
                    var sourceValue = displacement != 0
                        ? ReadM68040FpuEa(source, quickValue)
                        : new M68040FpuOperand(
                            State.M68040Fpu.FP[quickValue],
                            FloatingPointExceptionFlags.None);
                    var previousDestination = State.M68040Fpu.FP[register];
                    var execution = M68040FpuHelpers.ApplyOperation(
                        State.M68040Fpu,
                        register,
                        condition,
                        sourceValue.Value,
                        sourceValue.Flags,
                        sourceValue.Unsupported);
                    if (!execution.Supported)
                    {
                        RaiseM68040Format0Exception(11, State.LastInstructionProgramCounter, 34);
                        return true;
                    }

                    State.M68040Fpu.Fpiar = State.LastInstructionProgramCounter;
                    if (execution.ExceptionVector != 0)
                    {
                        if (execution.ExceptionStage == M68040FpuExceptionStage.PreInstruction)
                        {
                            State.M68040Fpu.PrepareUnsupportedData(
                                registerMask,
                                sourceValue.EffectiveAddress,
                                sourceValue.Value,
                                previousDestination,
                                postInstruction: false);
                            RaiseM68040Format0Exception(
                                execution.ExceptionVector,
                                State.LastInstructionProgramCounter,
                                34);
                            return true;
                        }

                        State.M68040Fpu.PrepareArithmeticException(
                            execution.ExceptionVector,
                            registerMask,
                            sourceValue.EffectiveAddress,
                            sourceValue.Value,
                            previousDestination);
                        RaiseM68040FpuFormat3Exception(
                            execution.ExceptionVector,
                            State.ProgramCounter,
                            sourceValue.EffectiveAddress,
                            34);
                        return true;
                    }

                    AddCycles(4);
                    return true;
                }
                case M68040FpuJitKind.UnimplementedOperation:
                {
                    var sourceValue = displacement != 0
                        ? ReadM68040FpuEa(source, quickValue)
                        : new M68040FpuOperand(
                            State.M68040Fpu.FP[quickValue],
                            FloatingPointExceptionFlags.None);
                    State.M68040Fpu.Fpiar = State.LastInstructionProgramCounter;
                    State.M68040Fpu.PrepareUnimplementedInstruction(
                        registerMask,
                        sourceValue.EffectiveAddress,
                        sourceValue.Value,
                        State.M68040Fpu.FP[register]);
                    RaiseM68040FpuFormat2Exception(
                        11,
                        State.ProgramCounter,
                        sourceValue.EffectiveAddress,
                        34);
                    return true;
                }
                case M68040FpuJitKind.LineFTrap:
                    RaiseM68040Format0Exception(11, State.LastInstructionProgramCounter, 34);
                    return true;
                case M68040FpuJitKind.SaveState:
                    if ((State.StatusRegister & M68kCpuState.Supervisor) == 0)
                    {
                        RaiseM68040Format0Exception(8, State.LastInstructionProgramCounter, 34);
                        return true;
                    }

                    WriteM68040FpuStateFrame(destination);
                    AddCycles(4);
                    return true;
                case M68040FpuJitKind.RestoreState:
                    if ((State.StatusRegister & M68kCpuState.Supervisor) == 0)
                    {
                        RaiseM68040Format0Exception(8, State.LastInstructionProgramCounter, 34);
                        return true;
                    }

                    if (!RestoreM68040FpuStateFrame(source))
                    {
                        AddCycles(4);
                    }

                    return true;
                default:
                    return false;
            }
        }

        private void ExecuteCompiledM68040FmoveControl(
            int register,
            ushort mask,
            bool toControl,
            bool addressRegister)
        {
            if (mask == 0)
            {
                return;
            }

            if (addressRegister)
            {
                if (toControl)
                {
                    State.M68040Fpu.Fpiar = State.A[register];
                }
                else if (register == 7)
                {
                    State.SetActiveStackPointer(State.M68040Fpu.Fpiar);
                }
                else
                {
                    State.A[register] = State.M68040Fpu.Fpiar;
                }

                return;
            }

            if ((mask & 0x1000) != 0)
            {
                if (toControl)
                {
                    State.M68040Fpu.Fpcr = State.D[register];
                }
                else
                {
                    State.D[register] = State.M68040Fpu.Fpcr;
                }
            }

            if ((mask & 0x0800) != 0)
            {
                if (toControl)
                {
                    State.M68040Fpu.Fpsr = State.D[register];
                }
                else
                {
                    State.D[register] = State.M68040Fpu.Fpsr;
                }
            }

            if ((mask & 0x0400) != 0)
            {
                if (toControl)
                {
                    State.M68040Fpu.Fpiar = State.D[register];
                }
                else
                {
                    State.D[register] = State.M68040Fpu.Fpiar;
                }
            }
        }

        private M68040FpuOperand ReadM68040FpuEa(M68kDecodedEa ea, int format)
        {
            if (ea.Kind == M68kJitEaKind.DataRegister)
            {
                var raw = State.D[ea.Register];
                var converted = M68040FpuHelpers.ReadDataRegister(raw, format);
                return new M68040FpuOperand(
                    converted.Value,
                    converted.Flags,
                    Unsupported: format == 1 &&
                        (raw & 0x7F80_0000u) == 0 &&
                        (raw & 0x007F_FFFFu) != 0);
            }

            if (ea.Kind == M68kJitEaKind.Immediate)
            {
                var converted = M68040FpuHelpers.ReadImmediate(format, ea.Extension0, ea.Extension1, ea.Immediate);
                var binaryBits = format == 5
                    ? ((ulong)ea.Extension0 << 48) | ((ulong)ea.Extension1 << 32) | ea.Immediate
                    : ea.Immediate;
                var unsupported = format switch
                {
                    1 => (binaryBits & 0x7F80_0000u) == 0 && (binaryBits & 0x007F_FFFFu) != 0,
                    5 => (binaryBits & 0x7FF0_0000_0000_0000UL) == 0 &&
                        (binaryBits & 0x000F_FFFF_FFFF_FFFFUL) != 0,
                    _ => false
                };
                return new M68040FpuOperand(converted.Value, converted.Flags, Unsupported: unsupported);
            }

            var originalAddressRegister = State.A[ea.Register];
            var address = ResolveM68040FpuMemoryAddress(ea, format, applySideEffects: true);
            try
            {
                return ReadM68040FpuMemoryOperand(format, address);
            }
            catch (M68040MmuFaultException) when (ea.Kind is M68kJitEaKind.AddressPredecrement or M68kJitEaKind.AddressPostincrement)
            {
                SetAddressRegister(ea.Register, originalAddressRegister);
                throw;
            }
        }

        private M68040FpuOperand ReadM68040FpuMemoryOperand(int format, uint address)
        {
            switch (format)
            {
                case 0:
                    return ExactM68040Fpu(
                        ExtF80Math.FromInt32(unchecked((int)ReadMemoryValue(address, M68kOperandSize.Long))),
                        address);
                case 1:
                {
                    var bits = ReadMemoryValue(address, M68kOperandSize.Long);
                    var converted = ExtF80Math.FromBinary32Bits(bits);
                    return new M68040FpuOperand(
                        converted.Value,
                        converted.Flags,
                        address,
                        HasEffectiveAddress: true,
                        Unsupported: (bits & 0x7F80_0000u) == 0 && (bits & 0x007F_FFFFu) != 0);
                }
                case 2:
                {
                    var value = ReadM68040Extended(address);
                    return new M68040FpuOperand(
                        value,
                        FloatingPointExceptionFlags.None,
                        address,
                        HasEffectiveAddress: true,
                        Unsupported: M68040FpuHelpers.IsUnsupportedDataType(value));
                }
                case 3:
                case 7:
                {
                    var word0 = ReadMemoryValue(address, M68kOperandSize.Long);
                    var word1 = ReadMemoryValue(address + 4, M68kOperandSize.Long);
                    var word2 = ReadMemoryValue(address + 8, M68kOperandSize.Long);
                    return new M68040FpuOperand(
                        ExtF80.FromBits((ushort)(word0 >> 16), ((ulong)word1 << 32) | word2),
                        FloatingPointExceptionFlags.None,
                        address,
                        HasEffectiveAddress: true,
                        Unsupported: true);
                }
                case 4:
                    return ExactM68040Fpu(
                        ExtF80Math.FromInt32(unchecked((short)ReadMemoryValue(address, M68kOperandSize.Word))),
                        address);
                case 5:
                {
                    var bits = ((ulong)ReadMemoryValue(address, M68kOperandSize.Long) << 32) |
                        ReadMemoryValue(address + 4, M68kOperandSize.Long);
                    var converted = ExtF80Math.FromBinary64Bits(bits);
                    return new M68040FpuOperand(
                        converted.Value,
                        converted.Flags,
                        address,
                        HasEffectiveAddress: true,
                        Unsupported: (bits & 0x7FF0_0000_0000_0000UL) == 0 &&
                            (bits & 0x000F_FFFF_FFFF_FFFFUL) != 0);
                }
                case 6:
                    return ExactM68040Fpu(
                        ExtF80Math.FromInt32(unchecked((sbyte)ReadMemoryValue(address, M68kOperandSize.Byte))),
                        address);
                default:
                    throw new M68kEmulationException($"Unsupported MC68040 FPU read format {format}.");
            }
        }

        private int WriteM68040FpuEa(
            M68kDecodedEa ea,
            ushort command,
            ExtF80 value,
            out uint effectiveAddress)
        {
            var format = (command >> 10) & 7;
            var source = value;
            if (M68040FpuHelpers.IsUnsupportedDataType(value))
            {
                effectiveAddress = ea.Kind == M68kJitEaKind.DataRegister
                    ? 0
                    : ResolveM68040FpuMemoryAddress(ea, format, applySideEffects: true);
                return 55;
            }

            if (format != 2)
            {
                value = M68040FpuHelpers.CanonicalizeOperand(value);
            }

            if (ea.Kind == M68kJitEaKind.DataRegister)
            {
                effectiveAddress = 0;
                var converted = M68040FpuHelpers.WriteDataRegister(
                    State.D[ea.Register],
                    format,
                    value,
                    State.M68040Fpu.Context.RoundingMode);
                var vector = ApplyM68040FpuDestinationExceptions(value, converted.Flags, format);
                if (M68040FpuHelpers.ShouldCommitDestination(format, vector))
                {
                    State.D[ea.Register] = converted.Value;
                }

                return vector;
            }

            var address = ResolveM68040FpuMemoryAddress(ea, format, applySideEffects: true);
            effectiveAddress = address;
            switch (format)
            {
                case 0:
                {
                    var converted = ExtF80Math.ToInt32(value, State.M68040Fpu.Context.RoundingMode);
                    var vector = ApplyM68040FpuDestinationExceptions(value, converted.Flags, format);
                    if (M68040FpuHelpers.ShouldCommitDestination(format, vector))
                    {
                        WriteM68040FpuLongword(
                            address,
                            M68040FpuHelpers.ResolveIntegerDestination(
                                value,
                                format,
                                converted.Value,
                                converted.Flags),
                            vector, command, source);
                    }
                    return vector;
                }
                case 1:
                {
                    var converted = ExtF80Math.ToBinary32Bits(value, State.M68040Fpu.Context.RoundingMode);
                    var vector = ApplyM68040FpuDestinationExceptions(value, converted.Flags, format);
                    if (M68040FpuHelpers.ShouldCommitDestination(format, vector))
                    {
                        WriteM68040FpuLongword(address, converted.Value, vector, command, source);
                    }
                    return vector;
                }
                case 2:
                {
                    var flags = value.Classification == ExtF80Class.SignalingNaN
                        ? FloatingPointExceptionFlags.Invalid
                        : FloatingPointExceptionFlags.None;
                    var vector = ApplyM68040FpuDestinationExceptions(value, flags, format);
                    if (vector == 0)
                    {
                        var stored = value.Classification == ExtF80Class.SignalingNaN
                            ? ExtF80.FromBits(value.SignExponent, value.Significand | 0x4000_0000_0000_0000UL)
                            : value;
                        WriteLong(address, (uint)stored.SignExponent << 16);
                        WriteLong(address + 4, (uint)(stored.Significand >> 32));
                        WriteM68040FpuLongword(address, (uint)stored.Significand, vector, command, source, offset: 8);
                    }

                    return vector;
                }
                case 3:
                case 7:
                    return 55;
                case 4:
                {
                    var converted = ExtF80Math.ToInt16(value, State.M68040Fpu.Context.RoundingMode);
                    var vector = ApplyM68040FpuDestinationExceptions(value, converted.Flags, format);
                    if (M68040FpuHelpers.ShouldCommitDestination(format, vector))
                    {
                        WriteMemoryValue(
                            address,
                            M68040FpuHelpers.ResolveIntegerDestination(
                                value,
                                format,
                                converted.Value,
                                converted.Flags),
                            M68kOperandSize.Word);
                    }
                    return vector;
                }
                case 5:
                {
                    var converted = ExtF80Math.ToBinary64Bits(value, State.M68040Fpu.Context.RoundingMode);
                    var vector = ApplyM68040FpuDestinationExceptions(value, converted.Flags, format);
                    if (M68040FpuHelpers.ShouldCommitDestination(format, vector))
                    {
                        WriteMemoryValue(address, (uint)(converted.Value >> 32), M68kOperandSize.Long);
                        WriteM68040FpuLongword(address, (uint)converted.Value, vector, command, source, offset: 4);
                    }

                    return vector;
                }
                case 6:
                {
                    var converted = ExtF80Math.ToInt8(value, State.M68040Fpu.Context.RoundingMode);
                    var vector = ApplyM68040FpuDestinationExceptions(value, converted.Flags, format);
                    if (M68040FpuHelpers.ShouldCommitDestination(format, vector))
                    {
                        WriteMemoryValue(
                            address,
                            M68040FpuHelpers.ResolveIntegerDestination(
                                value,
                                format,
                                converted.Value,
                                converted.Flags),
                            M68kOperandSize.Byte);
                    }
                    return vector;
                }
                default:
                    throw new M68kEmulationException($"Unsupported MC68040 FPU write format {format}.");
            }
        }

        private void WriteM68040FpuLongword(
            uint address, uint value, int pendingVector, ushort command, ExtF80 source, uint offset = 0)
        {
            try
            {
                WriteLong(address + offset, value);
            }
            catch (M68040MmuFaultException ex)
            {
                ex.CompleteFaultedFpuLongWrite(State, address, pendingVector, command, source);
                throw;
            }
        }

        private ExtF80 ReadM68040Extended(uint address)
        {
            var signExponent = (ushort)(ReadMemoryValue(address, M68kOperandSize.Long) >> 16);
            var significand = ((ulong)ReadMemoryValue(address + 4, M68kOperandSize.Long) << 32) |
                ReadMemoryValue(address + 8, M68kOperandSize.Long);
            return ExtF80.FromBits(signExponent, significand);
        }

        private int ApplyM68040FpuDestinationExceptions(
            ExtF80 value,
            FloatingPointExceptionFlags flags,
            int format)
            => M68040FpuHelpers.ApplyDestinationExceptions(State.M68040Fpu, value, flags, format);

        private static M68040FpuOperand ExactM68040Fpu(ExtF80 value, uint effectiveAddress = 0)
            => new(
                value,
                FloatingPointExceptionFlags.None,
                effectiveAddress,
                effectiveAddress != 0);

        private uint ResolveM68040FpuMemoryAddress(M68kDecodedEa ea, int format, bool applySideEffects)
        {
            var byteSize = M68040FpuHelpers.FormatByteSize(format);
            return ea.Kind switch
            {
                M68kJitEaKind.AddressIndirect => State.A[ea.Register],
                M68kJitEaKind.AddressPostincrement => ResolveM68040FpuPostincrement(ea.Register, byteSize, applySideEffects),
                M68kJitEaKind.AddressPredecrement => ResolveM68040FpuPredecrement(ea.Register, byteSize, applySideEffects),
                M68kJitEaKind.AddressDisplacement => unchecked((uint)(State.A[ea.Register] + (int)(short)ea.Extension0)),
                M68kJitEaKind.AbsoluteLong => ((uint)ea.Extension0 << 16) | ea.Extension1,
                _ => throw new M68kEmulationException("MC68040 FPU effective address is not memory-addressable.")
            };
        }

        private void WriteM68040FpuStateFrame(M68kDecodedEa ea)
        {
            var stateFrame = M68040FpuHelpers.CurrentStateFrame(State.M68040Fpu);
            var header = (ushort)(stateFrame >> 16);
            var size = M68040FpuHelpers.StateFrameSize(header);
            var address = ResolveM68040FpuStateFrameAddress(ea, size);
            try
            {
                for (var offset = 0u; offset < size; offset += 4)
                {
                    WriteMemoryValue(
                        unchecked(address + offset),
                        M68040FpuHelpers.GetStateFrameLong(State.M68040Fpu, offset),
                        M68kOperandSize.Long);
                }
            }
            catch (M68040MmuFaultException ex)
            {
                ex.RetainLongwordWriteback();
                throw;
            }

            if (ea.Kind == M68kJitEaKind.AddressPredecrement)
                SetAddressRegister(ea.Register, address);
            State.M68040Fpu.LastStateFrameAddress = address;
            State.M68040Fpu.LastStateFrameHeader = header;
            State.M68040Fpu.LastStateFrameSize = size;
            State.M68040Fpu.LastStateFrameRestore = false;
            State.M68040Fpu.ConsumeSavedStateFrame();
        }

        private bool RestoreM68040FpuStateFrame(M68kDecodedEa ea)
        {
            var address = ResolveM68040FpuStateFrameAddress(ea, M68040FpuHelpers.IdleStateFrameSize);
            var header = (ushort)(ReadMemoryValue(address, M68kOperandSize.Long) >> 16);
            if (!M68040FpuHelpers.TryGetStateFrameKind(header, out var kind))
            {
                RaiseM68040Format0Exception(14, State.LastInstructionProgramCounter, 34);
                return true;
            }

            var size = M68040FpuHelpers.StateFrameSize(header);
            Span<uint> payload = stackalloc uint[(int)(size / 4) - 1];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = ReadMemoryValue(unchecked(address + (uint)(i + 1) * 4), M68kOperandSize.Long);

            M68040FpuHelpers.CommitRestoredStateFrame(State.M68040Fpu, address, header, kind, payload);
            if (ea.Kind == M68kJitEaKind.AddressPostincrement)
                SetAddressRegister(ea.Register, unchecked(address + size));

            return false;
        }

        private uint ResolveM68040FpuStateFrameAddress(M68kDecodedEa ea, uint byteSize)
        {
            return ea.Kind switch
            {
                M68kJitEaKind.AddressIndirect or M68kJitEaKind.AddressPostincrement => State.A[ea.Register],
                M68kJitEaKind.AddressPredecrement => unchecked(State.A[ea.Register] - byteSize),
                M68kJitEaKind.AddressDisplacement => unchecked((uint)(State.A[ea.Register] + (int)(short)ea.Extension0)),
                M68kJitEaKind.AbsoluteLong => ((uint)ea.Extension0 << 16) | ea.Extension1,
                _ => throw new M68kEmulationException("MC68040 FPU state-frame address is not memory-addressable.")
            };
        }

        private uint ResolveM68040FpuPostincrement(int register, uint byteSize, bool applySideEffects)
        {
            var address = State.A[register];
            if (applySideEffects)
            {
                var updated = address + (register == 7 && byteSize == 1 ? 2u : byteSize);
                if (register == 7)
                {
                    State.SetActiveStackPointer(updated);
                }
                else
                {
                    State.A[register] = updated;
                }
            }

            return address;
        }

        private uint ResolveM68040FpuPredecrement(int register, uint byteSize, bool applySideEffects)
        {
            var decrement = register == 7 && byteSize == 1 ? 2u : byteSize;
            var address = State.A[register] - decrement;
            if (applySideEffects)
            {
                if (register == 7)
                {
                    State.SetActiveStackPointer(address);
                }
                else
                {
                    State.A[register] = address;
                }
            }

            return address;
        }

        private bool ExecuteCompiledM68040Fallback(uint instructionPc)
        {
            if (_cpuModel != M68kJitCpuModel.M68040)
            {
                return false;
            }

            State.ProgramCounter = Normalize(instructionPc);
            _compiledInstructionCycleFloorActive = false;
            var opcodeAvailable = TryReadInstructionWord(instructionPc, out var opcode);
            _fallback.ExecuteInstruction();
            if (opcodeAvailable)
            {
                RecordM68040FpuFallback(opcode);
            }

            if (opcodeAvailable && ShouldFlushM68040JitAfterFallback(instructionPc, opcode))
            {
                _counters.Invalidations++;
                ClearRuntimeState();
            }

            return true;
        }

        private void ExecuteCompiledStatusImmediate(int operationValue, uint immediate)
        {
            var operation = (M68kJitOperation)operationValue;
            if (operation == M68kJitOperation.MoveToCcr)
            {
                SetCcr((ushort)immediate);
                AddCycles(16);
                return;
            }

            if (operation == M68kJitOperation.MoveToSr)
            {
                if (!State.GetFlag(M68kCpuState.Supervisor))
                {
                    RaiseException(8, State.LastInstructionProgramCounter, 34);
                    return;
                }

                State.StatusRegister = (ushort)immediate;
                AddCycles(16);
                return;
            }

            var status = State.StatusRegister;
            var result = operation switch
            {
                M68kJitOperation.OriToCcr or M68kJitOperation.OriToSr => status | (ushort)immediate,
                M68kJitOperation.AndiToCcr or M68kJitOperation.AndiToSr => status & (ushort)immediate,
                M68kJitOperation.EoriToCcr or M68kJitOperation.EoriToSr => status ^ (ushort)immediate,
                _ => status
            };

            if (operation is M68kJitOperation.OriToCcr or M68kJitOperation.AndiToCcr or M68kJitOperation.EoriToCcr)
            {
                SetCcr((ushort)result);
                AddCycles(20);
                return;
            }

            if (!State.GetFlag(M68kCpuState.Supervisor))
            {
                RaiseException(8, State.LastInstructionProgramCounter, 34);
                return;
            }

            State.StatusRegister = (ushort)result;
            AddCycles(20);
        }

        private bool ExecuteCompiledMoveToStatus(
            int operationValue,
            int sourceKindValue,
            int sourceRegister,
            uint sourceExtensionAddress,
            ushort sourceExtension0,
            ushort sourceExtension1,
            uint sourceImmediate)
        {
            var operation = (M68kJitOperation)operationValue;
            if (operation == M68kJitOperation.MoveToSr &&
                !State.GetFlag(M68kCpuState.Supervisor))
            {
                RaiseException(8, State.LastInstructionProgramCounter, 34);
                return true;
            }

            var source = new M68kDecodedEa(
                (M68kJitEaKind)sourceKindValue,
                sourceRegister,
                sourceExtensionAddress,
                sourceExtension0,
                sourceExtension1,
                sourceImmediate);
            if (source.IsMemory &&
                (ResolveEaAddress(source, M68kOperandSize.Word, applySideEffects: false) & 1) != 0)
            {
                var instructionPc = State.LastInstructionProgramCounter;
                State.ProgramCounter = instructionPc;
                State.Cycles = _compiledInstructionPreviousCycle;
                _compiledInstructionCycleFloorActive = false;
                _fallback.ExecuteInstruction();
                _classicCompiledBusSynchronized = false;
                _counters.FallbackInstructions++;
                RecordFallbackAttribution(instructionPc, opcodeAvailable: true, opcode: State.LastOpcode);
                return true;
            }

            var value = (ushort)ReadEaValue(source, M68kOperandSize.Word);
            if (operation == M68kJitOperation.MoveToCcr)
            {
                SetCcr(value);
            }
            else
            {
                State.StatusRegister = value;
            }

            AddCycles(12 + GetEaOperandCyclesForTiming(source, M68kOperandSize.Word));
            return true;
        }

        private static int GetM68040FpuConditionTruthMask(int condition)
        {
            var mask = 0;
            for (var status = 0; status < 16; status++)
            {
                var nan = (status & 0x1) != 0;
                var zero = (status & 0x4) != 0;
                var negative = (status & 0x8) != 0;
                var matches = (condition & 0x0F) switch
                {
                    0x0 => false,
                    0x1 => zero,
                    0x2 => !(nan || zero || negative),
                    0x3 => zero || !(nan || negative),
                    0x4 => negative && !nan,
                    0x5 => zero || (negative && !nan),
                    0x6 => !zero && !nan,
                    0x7 => !nan,
                    0x8 => nan,
                    0x9 => nan || zero,
                    0xA => nan || !(zero || negative),
                    0xB => nan || zero || !negative,
                    0xC => nan || negative,
                    0xD => nan || zero || negative,
                    0xE => nan || !zero,
                    _ => true
                };
                if (matches)
                {
                    mask |= 1 << status;
                }
            }

            return mask;
        }

        private bool ExecuteCompiledM68040Move16(
            uint instructionPc,
            int sourceRegister,
            int destinationRegister)
        {
            var sourcePhysical = State.A[sourceRegister] & ~15u;
            var destinationPhysical = State.A[destinationRegister] & ~15u;
            // A bulk copy is only eligible for identity-mapped direct RAM.
            // A map without stable range information must observe each burst
            // beat in order, including accepted reads before a failed write.
            if (_cpuModel != M68kJitCpuModel.M68040 ||
                _m68040Move16CopyStrategy == M68040Move16CopyStrategy.Fallback ||
                !State.M68040Mmu.DirectIdentityAccessEnabled ||
                !_hasStablePhysicalMapping ||
                !TryResolveM68040DirectRam(sourcePhysical, 16, out var sourceMemory, out var sourceOffset, out var sourceKind) ||
                !TryResolveM68040DirectRam(destinationPhysical, 16, out var destinationMemory, out var destinationOffset, out var destinationKind) ||
                !AreM68040PhysicalLongwordsMapped(sourcePhysical, 16, M68kBusAccessKind.CpuDataRead) ||
                !AreM68040PhysicalLongwordsMapped(destinationPhysical, 16, M68kBusAccessKind.CpuDataWrite))
            {
                _counters.M68040Move16Fallbacks++;
                ExecuteCompiledM68040Fallback(instructionPc);
                return false;
            }

            var cycles = State.Cycles;
            var sourcePseudoFast = sourceKind == M68kJitDirectRamBankKind.PseudoFast;
            var destinationPseudoFast = destinationKind == M68kJitDirectRamBankKind.PseudoFast;
            var timing = (_fallback as M68kAdvancedTimingInterpreter)?.Timing;
            if (sourcePseudoFast || destinationPseudoFast)
            {
                if (timing == null)
                {
                    _counters.M68040Move16Fallbacks++;
                    ExecuteCompiledM68040Fallback(instructionPc);
                    return false;
                }
                FlushM68040DirectRamWork(ref cycles);
            }

            CopyM68040Move16(sourceMemory, sourceOffset, destinationMemory, destinationOffset);
            if (sourcePseudoFast || destinationPseudoFast)
            {
                var completedCycle = _directRamBus!.ReplayJitMove16PseudoFastAccesses(
                    Math.Max(cycles, timing!.NextBusRequestMachineCycle),
                    ref cycles,
                    sourcePseudoFast ? sourcePhysical | (State.A[sourceRegister] & 15u) : null,
                    destinationPseudoFast ? destinationPhysical | (State.A[destinationRegister] & 15u) : null);
                timing.RecordPostedBusCompletion(completedCycle);
                cycles++;
                _counters.M68040DirectPseudoFastTimingFlushes++;
            }

            if (sourcePseudoFast)
            {
                _counters.M68040DirectPseudoFastReads += 4;
            }
            else
            {
                _counters.M68040DirectRealFastReads += 4;
                _counters.V2ZeroWaitReadRealFast += 4;
            }

            if (destinationPseudoFast)
            {
                _counters.M68040DirectPseudoFastWrites += 4;
            }
            else
            {
                _counters.M68040DirectRealFastWrites += 4;
                _counters.V2ZeroWaitWriteRealFast += 4;
            }

            RecordM68040DirectRamDirtyRange(destinationPhysical, 16);
            State.Cycles = cycles;
            State.A[sourceRegister] += 16;
            if (destinationRegister != sourceRegister)
            {
                State.A[destinationRegister] += 16;
            }
            _counters.M68040Move16DirectCopies++;
            AddCycles(4);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CopyM68040Move16(
            byte[] sourceMemory,
            int sourceOffset,
            byte[] destinationMemory,
            int destinationOffset)
        {
            ref var source = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(sourceMemory), sourceOffset);
            ref var destination = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(destinationMemory), destinationOffset);
            switch (_m68040Move16CopyStrategy)
            {
                case M68040Move16CopyStrategy.Vector128:
                    CopyM68040Move16Vector128(ref source, ref destination);
                    _counters.M68040Move16Vector128Copies++;
                    break;
                case M68040Move16CopyStrategy.UInt64:
                    CopyM68040Move16UInt64(ref source, ref destination);
                    _counters.M68040Move16UInt64Copies++;
                    break;
                default:
                    CopyM68040Move16UInt32(ref source, ref destination);
                    _counters.M68040Move16UInt32Copies++;
                    break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyM68040Move16Vector128(ref byte source, ref byte destination)
        {
            var value = Unsafe.ReadUnaligned<Vector128<byte>>(ref source);
            Unsafe.WriteUnaligned(ref destination, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyM68040Move16UInt64(ref byte source, ref byte destination)
        {
            var value0 = Unsafe.ReadUnaligned<ulong>(ref source);
            var value1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, 8));
            Unsafe.WriteUnaligned(ref destination, value0);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 8), value1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyM68040Move16UInt32(ref byte source, ref byte destination)
        {
            var value0 = Unsafe.ReadUnaligned<uint>(ref source);
            var value1 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, 4));
            var value2 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, 8));
            var value3 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, 12));
            Unsafe.WriteUnaligned(ref destination, value0);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 4), value1);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 8), value2);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 12), value3);
        }

        private static M68040Move16CopyStrategy ResolveM68040Move16CopyStrategy(
            M68040Move16CopyStrategy strategy)
            => strategy == M68040Move16CopyStrategy.Auto
                ? (Vector128.IsHardwareAccelerated
                    ? M68040Move16CopyStrategy.Vector128
                    : M68040Move16CopyStrategy.UInt64)
                : strategy;

        private void ExecuteCompiledPea(
            int sourceKindValue,
            int sourceRegister,
            uint sourceExtensionAddress,
            ushort sourceExtension0,
            ushort sourceExtension1)
        {
            var source = new M68kDecodedEa(
                (M68kJitEaKind)sourceKindValue,
                sourceRegister,
                sourceExtensionAddress,
                sourceExtension0,
                sourceExtension1,
                0);
            var address = ResolveEaAddress(source, M68kOperandSize.Long, applySideEffects: false);
            if (_fallback is M68040Interpreter accelerator)
                accelerator.PushInstructionStackLong(address, State.ProgramCounter);
            else
                PushLong(address);
            AddCycles(GetPeaCyclesForTiming(source));
        }

        private bool ExecuteCompiledMovem(
            int eaKind,
            int eaRegister,
            uint eaExtensionAddress,
            ushort eaExtension0,
            ushort eaExtension1,
            int sizeValue,
            ushort registerMask,
            int variant)
        {
            var ea = new M68kDecodedEa(
                (M68kJitEaKind)eaKind,
                eaRegister,
                eaExtensionAddress,
                eaExtension0,
                eaExtension1,
                0);
            ExecuteMovem(ea, (M68kOperandSize)sizeValue, registerMask, memoryToRegisters: variant != 0);
            return true;
        }

        private bool ExecuteCompiledMovemForV2Batch(
            int eaKind,
            int eaRegister,
            uint eaExtensionAddress,
            ushort eaExtension0,
            ushort eaExtension1,
            int sizeValue,
            ushort registerMask,
            int variant)
        {
            var ea = new M68kDecodedEa(
                (M68kJitEaKind)eaKind,
                eaRegister,
                eaExtensionAddress,
                eaExtension0,
                eaExtension1,
                0);
            ExecuteMovem(ea, (M68kOperandSize)sizeValue, registerMask, memoryToRegisters: variant != 0, useV2Memory: true);
            return true;
        }

        private bool ExecuteCompiledJumpTo(uint target, bool link, int cycles, bool absoluteLong)
        {
            if (link)
            {
                if (absoluteLong || _cpuModel == M68kJitCpuModel.M68040)
                    PushBranchReturnAddress(State.ProgramCounter, target);
                else
                    PushLong(State.ProgramCounter);
            }

            State.ProgramCounter = _cpuModel == M68kJitCpuModel.M68040 ? target : Normalize(target);
            AddCycles(cycles);
            return true;
        }

        private void ExecuteV2DivideByZero()
        {
            RaiseException(5, State.ProgramCounter, 38);
        }

        private bool ExecuteCompiledMultiplyDivideValue(uint sourceValue, int register, bool signed, bool divide, int sourceEaCycles)
        {
            if (!divide)
            {
                if (signed)
                {
                    State.D[register] = unchecked((uint)(unchecked((short)State.D[register]) * unchecked((short)sourceValue)));
                }
                else
                {
                    State.D[register] = (uint)((ushort)State.D[register] * (ushort)sourceValue);
                }

                SetLogicFlags(State.D[register], M68kOperandSize.Long);
                AddCycles(GetMultiplyCycles(sourceEaCycles, sourceValue, signed));
                return true;
            }

            var divisor = sourceValue & 0xFFFF;
            if (divisor == 0)
            {
                RaiseException(5, State.ProgramCounter, 38);
                return true;
            }

            var dividend = State.D[register];
            if (!signed)
            {
                var quotient = dividend / divisor;
                var remainder = dividend % divisor;
                if ((quotient & 0xFFFF_0000) != 0)
                {
                    State.SetFlag(M68kCpuState.Overflow, true);
                }
                else
                {
                    State.D[register] = ((remainder & 0xFFFF) << 16) | (quotient & 0xFFFF);
                    State.SetNegativeZero(quotient, M68kOperandSize.Word);
                    State.SetFlag(M68kCpuState.Overflow, false);
                    State.SetFlag(M68kCpuState.Carry, false);
                }

                AddCycles(4 + GetDivideCycles(sourceEaCycles, dividend, (ushort)divisor, signed: false));
                return true;
            }

            var signedDivisor = unchecked((short)divisor);
            var signedDividend = unchecked((int)dividend);
            var signedQuotient = (long)signedDividend / signedDivisor;
            var signedRemainder = (long)signedDividend % signedDivisor;
            if (signedQuotient < short.MinValue || signedQuotient > short.MaxValue)
            {
                State.SetFlag(M68kCpuState.Overflow, true);
            }
            else
            {
                var quotient = unchecked((uint)(int)signedQuotient);
                var remainder = unchecked((uint)(int)signedRemainder);
                State.D[register] = ((remainder & 0xFFFF) << 16) | (quotient & 0xFFFF);
                State.SetNegativeZero(quotient, M68kOperandSize.Word);
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
            }

            AddCycles(4 + GetDivideCycles(sourceEaCycles, dividend, (ushort)divisor, signed: true));
            return true;
        }

        private bool ExecuteMove(M68kDecodedEa source, M68kDecodedEa destination, M68kOperandSize size)
        {
            var value = ReadEaValue(source, size);
            WriteEaValue(destination, size, value);
            SetLogicFlags(value, size);
            AddCycles(EstimateMoveCycles(source, destination, size));
            return true;
        }

        private bool ExecuteMovea(M68kDecodedEa source, int register, M68kOperandSize size)
        {
            var value = ReadEaValue(source, size);
            if (size == M68kOperandSize.Word)
            {
                value = M68kCpuState.SignExtend(value, M68kOperandSize.Word);
            }

            SetAddressRegister(register, value);
            AddCycles(EstimateMoveCycles(source, new M68kDecodedEa(M68kJitEaKind.AddressRegister, register, 0, 0, 0, 0), size));
            return true;
        }

        private bool ExecuteAddressArithmetic(bool compareOnly, bool add, M68kDecodedEa source, int register, M68kOperandSize size)
        {
            var value = ReadEaValue(source, size);
            var extended = size == M68kOperandSize.Word ? M68kCpuState.SignExtend(value, M68kOperandSize.Word) : value;
            if (compareOnly)
            {
                _ = Subtract(State.A[register], extended, M68kOperandSize.Long, setExtend: false);
            }
            else if (add)
            {
                SetAddressRegister(register, State.A[register] + extended);
            }
            else
            {
                SetAddressRegister(register, State.A[register] - extended);
            }

            AddCycles(compareOnly
                ? GetCompareAddressCyclesForTiming(source, size)
                : GetAddressArithmeticCyclesForTiming(source, size));
            return true;
        }

        private void ExecuteCmpm(M68kDecodedEa source, M68kDecodedEa destination, M68kOperandSize size)
        {
            var sourceAddress = State.A[source.Register];
            var sourceValue = ReadEaValue(source, size);
            uint destinationValue;
            try
            {
                destinationValue = ReadEaValue(destination, size);
            }
            catch (M68040MmuFaultException) when (size == M68kOperandSize.Long)
            {
                SetAddressRegister(source.Register, sourceAddress);
                throw;
            }
            _ = Subtract(destinationValue, sourceValue, size, setExtend: false);
            AddCycles(size == M68kOperandSize.Long ? 20 : 12);
        }

        private void ExecuteNeg(M68kDecodedEa destination, M68kOperandSize size)
        {
            var value = ReadEaForModify(destination, size, out var resolvedAddress, out var memory);
            var result = Subtract(0, value, size, setExtend: true);
            WriteResolvedEa(destination, size, result, resolvedAddress, memory);
            AddCycles(GetUnaryCyclesForTiming(M68kJitOperation.Neg, destination, size));
        }

        private void ExecuteNegx(M68kDecodedEa destination, M68kOperandSize size)
        {
            var value = ReadEaForModify(destination, size, out var resolvedAddress, out var memory);
            var packed = M68kIntegerSemantics.Negx(value, State.StatusRegister, (int)size);
            State.StatusRegister = (ushort)(packed >> 32);
            WriteResolvedEa(destination, size, (uint)packed, resolvedAddress, memory);
            AddCycles(GetUnaryCyclesForTiming(M68kJitOperation.Negx, destination, size));
        }

        private void ExecuteNot(M68kDecodedEa destination, M68kOperandSize size)
        {
            var value = ReadEaForModify(destination, size, out var resolvedAddress, out var memory);
            var result = (~value) & M68kCpuState.Mask(size);
            WriteResolvedEa(destination, size, result, resolvedAddress, memory);
            SetLogicFlags(result, size);
            AddCycles(GetUnaryCyclesForTiming(M68kJitOperation.Not, destination, size));
        }

        private void ExecuteBcdArithmetic(M68kDecodedEa source, M68kDecodedEa destination, bool subtract)
        {
            var memoryMode = source.Kind == M68kJitEaKind.AddressPredecrement &&
                destination.Kind == M68kJitEaKind.AddressPredecrement;
            byte sourceValue;
            byte destinationValue;
            uint destinationAddress = 0;

            if (memoryMode)
            {
                SetAddressRegister(source.Register, State.A[source.Register] - AddressIncrement(source.Register, M68kOperandSize.Byte));
                SetAddressRegister(destination.Register, State.A[destination.Register] - AddressIncrement(destination.Register, M68kOperandSize.Byte));
                sourceValue = (byte)ReadMemoryValue(State.A[source.Register], M68kOperandSize.Byte);
                destinationAddress = State.A[destination.Register];
                destinationValue = (byte)ReadMemoryValue(destinationAddress, M68kOperandSize.Byte);
            }
            else
            {
                sourceValue = (byte)State.D[source.Register];
                destinationValue = (byte)State.D[destination.Register];
            }

            var extend = State.GetFlag(M68kCpuState.Extend) ? 1 : 0;
            var overflow = false;
            var result = subtract
                ? M68kIntegerSemantics.SubtractBcdByte(destinationValue, sourceValue, extend, out var carry, out overflow)
                : M68kIntegerSemantics.AddBcdByte(destinationValue, sourceValue, extend, out carry, out overflow);

            if (memoryMode)
            {
                WriteMemoryValue(destinationAddress, result, M68kOperandSize.Byte);
            }
            else
            {
                WriteDataRegister(destination.Register, result, M68kOperandSize.Byte);
            }

            SetBcdFlags(result, carry, overflow);
            AddCycles(memoryMode ? 18 : 6);
        }

        private void ExecuteNbcd(M68kDecodedEa destination)
        {
            var value = ReadEaForModify(destination, M68kOperandSize.Byte, out var resolvedAddress, out var memory);
            var extend = State.GetFlag(M68kCpuState.Extend) ? 1 : 0;
            var result = M68kIntegerSemantics.SubtractBcdByte(0, (byte)value, extend, out var carry, out var overflow);
            WriteResolvedEa(destination, M68kOperandSize.Byte, result, resolvedAddress, memory);
            SetBcdFlags(result, carry, overflow);
            AddCycles(memory ? 8 + GetEaOperandCyclesForTiming(destination, M68kOperandSize.Byte) : 6);
        }

        private bool ExecuteBinaryArithmetic(
            bool add,
            bool logical,
            M68kDecodedEa source,
            M68kDecodedEa destination,
            int register,
            M68kOperandSize size,
            bool registerToEa)
        {
            _ = logical;
            var regValue = State.D[register] & M68kCpuState.Mask(size);
            if (registerToEa)
            {
                var destinationValue = ReadEaForModify(destination, size, out var resolvedAddress, out var memory);
                var result = add
                    ? Add(destinationValue, regValue, size, setExtend: true)
                    : Subtract(destinationValue, regValue, size, setExtend: true);
                WriteResolvedEa(destination, size, result, resolvedAddress, memory);
            }
            else
            {
                var sourceValue = ReadEaValue(source, size);
                var result = add
                    ? Add(regValue, sourceValue, size, setExtend: true)
                    : Subtract(regValue, sourceValue, size, setExtend: true);
                WriteDataRegister(register, result, size);
            }

            AddCycles(registerToEa
                ? GetAluDataToEaCyclesForTiming(destination, size)
                : GetAluEaToDataCyclesForTiming(source, size));
            return true;
        }

        private void ExecuteMultiply(M68kDecodedEa source, int register, bool signed)
        {
            uint sourceValue;
            if (signed)
            {
                sourceValue = ReadEaValue(source, M68kOperandSize.Word);
                State.D[register] = unchecked((uint)(unchecked((short)State.D[register]) * unchecked((short)sourceValue)));
            }
            else
            {
                sourceValue = ReadEaValue(source, M68kOperandSize.Word) & 0xFFFF;
                State.D[register] = (uint)((ushort)State.D[register] * (ushort)sourceValue);
            }

            SetLogicFlags(State.D[register], M68kOperandSize.Long);
            AddCycles(GetMultiplyCycles(GetEaOperandCyclesForTiming(source, M68kOperandSize.Word), sourceValue, signed));
        }

        private void ExecuteDivide(M68kDecodedEa source, int register, bool signed)
        {
            var divisor = ReadEaValue(source, M68kOperandSize.Word) & 0xFFFF;
            if (divisor == 0)
            {
                RaiseException(5, State.ProgramCounter, 38);
                return;
            }

            var dividend = State.D[register];
            if (!signed)
            {
                var quotient = dividend / divisor;
                var remainder = dividend % divisor;
                if ((quotient & 0xFFFF_0000) != 0)
                {
                    State.SetFlag(M68kCpuState.Overflow, true);
                }
                else
                {
                    State.D[register] = ((remainder & 0xFFFF) << 16) | (quotient & 0xFFFF);
                    State.SetNegativeZero(quotient, M68kOperandSize.Word);
                    State.SetFlag(M68kCpuState.Overflow, false);
                    State.SetFlag(M68kCpuState.Carry, false);
                }

                AddCycles(4 + GetDivideCycles(GetEaOperandCyclesForTiming(source, M68kOperandSize.Word), dividend, (ushort)divisor, signed: false));
                return;
            }

            var signedDivisor = unchecked((short)divisor);
            var signedDividend = unchecked((int)dividend);
            var signedQuotient = (long)signedDividend / signedDivisor;
            var signedRemainder = (long)signedDividend % signedDivisor;
            if (signedQuotient < short.MinValue || signedQuotient > short.MaxValue)
            {
                State.SetFlag(M68kCpuState.Overflow, true);
            }
            else
            {
                var quotient = unchecked((uint)(int)signedQuotient);
                var remainder = unchecked((uint)(int)signedRemainder);
                State.D[register] = ((remainder & 0xFFFF) << 16) | (quotient & 0xFFFF);
                State.SetNegativeZero(quotient, M68kOperandSize.Word);
                State.SetFlag(M68kCpuState.Overflow, false);
                State.SetFlag(M68kCpuState.Carry, false);
            }

            AddCycles(4 + GetDivideCycles(GetEaOperandCyclesForTiming(source, M68kOperandSize.Word), dividend, (ushort)divisor, signed: true));
        }

        private bool ExecuteBinaryLogical(
            int operation,
            M68kDecodedEa source,
            M68kDecodedEa destination,
            int register,
            M68kOperandSize size,
            bool registerToEa)
        {
            var regValue = State.D[register] & M68kCpuState.Mask(size);
            if (registerToEa)
            {
                var destinationValue = ReadEaForModify(destination, size, out var resolvedAddress, out var memory);
                var result = operation switch
                {
                    0 => destinationValue & regValue,
                    1 => destinationValue | regValue,
                    _ => destinationValue ^ regValue
                };
                WriteResolvedEa(destination, size, result, resolvedAddress, memory);
                SetLogicFlags(result, size);
            }
            else
            {
                var sourceValue = ReadEaValue(source, size);
                var result = operation == 0 ? regValue & sourceValue : regValue | sourceValue;
                WriteDataRegister(register, result, size);
                SetLogicFlags(result, size);
            }

            AddCycles(registerToEa
                ? GetAluDataToEaCyclesForTiming(destination, size)
                : GetAluEaToDataCyclesForTiming(source, size));
            return true;
        }

        private bool ExecuteImmediateArithmetic(
            bool add,
            int logicalOperation,
            uint immediate,
            M68kDecodedEa destination,
            M68kOperandSize size)
        {
            var destinationValue = ReadEaForModify(destination, size, out var resolvedAddress, out var memory);
            uint result;
            if (logicalOperation != 0)
            {
                result = logicalOperation switch
                {
                    1 => destinationValue & immediate,
                    2 => destinationValue | immediate,
                    _ => destinationValue ^ immediate
                };
                WriteResolvedEa(destination, size, result, resolvedAddress, memory);
                SetLogicFlags(result, size);
            }
            else
            {
                result = add
                    ? Add(destinationValue, immediate, size, setExtend: true)
                    : Subtract(destinationValue, immediate, size, setExtend: true);
                WriteResolvedEa(destination, size, result, resolvedAddress, memory);
            }

            AddCycles(GetImmediateAluCyclesForTiming(destination, size));
            return true;
        }

        private bool ExecuteQuickArithmetic(bool add, int value, M68kDecodedEa destination, M68kOperandSize size)
        {
            if (destination.Kind == M68kJitEaKind.AddressRegister)
            {
                var delta = M68kCpuState.SignExtend((uint)value, size);
                SetAddressRegister(destination.Register, add ? State.A[destination.Register] + delta : State.A[destination.Register] - delta);
                AddCycles(8);
                return true;
            }

            var destinationValue = ReadEaForModify(destination, size, out var resolvedAddress, out var memory);
            var result = add
                ? Add(destinationValue, (uint)value, size, setExtend: true)
                : Subtract(destinationValue, (uint)value, size, setExtend: true);
            WriteResolvedEa(destination, size, result, resolvedAddress, memory);
            AddCycles(size == M68kOperandSize.Long ? 8 : 4);
            return true;
        }

        private bool ExecuteDbcc(int register, int condition, uint branchBase, int displacement)
        {
            if (!CheckCondition(condition))
            {
                var counter = (ushort)((State.D[register] & 0xFFFF) - 1);
                State.D[register] = (State.D[register] & 0xFFFF_0000) | counter;
                if (counter != 0xFFFF)
                {
                    State.ProgramCounter = Normalize(branchBase + unchecked((uint)displacement));
                    AddCycles(10);
                }
                else
                {
                    AddCycles(14);
                }
            }
            else
            {
                AddCycles(12);
            }

            return true;
        }

        private bool ExecuteJump(M68kDecodedEa source, bool link)
        {
            var target = ResolveEaAddress(source, M68kOperandSize.Long, applySideEffects: false);
            var cycles = link ? GetJsrCyclesForTiming(source) : GetJmpCyclesForTiming(source);
            return ExecuteCompiledJumpTo(target, link, cycles, source.Kind == M68kJitEaKind.AbsoluteLong);
        }

        private void ExecuteMovem(M68kDecodedEa ea, M68kOperandSize size, ushort registerMask,
            bool memoryToRegisters, bool useV2Memory = false)
        {
            if (useV2Memory && _uncachedFastRamTraces && memoryToRegisters && size == M68kOperandSize.Long &&
                TryLoadZeroWaitMovemLong(ea, registerMask))
                return;

            var address = ResolveEaAddress(ea, size, applySideEffects: false);
            try
            {
                if (useV2Memory)
                    ExecuteMovemTransfersForV2Batch(ea, size, registerMask, memoryToRegisters, address);
                else
                    ExecuteMovemTransfers(ea, size, registerMask, memoryToRegisters, address);
            }
            catch (M68040MmuFaultException ex) when (_cpuModel == M68kJitCpuModel.M68040 &&
                ex.Fault.AccessKind == (memoryToRegisters ? M68kBusAccessKind.CpuDataRead : M68kBusAccessKind.CpuDataWrite))
            {
                throw new M68040MmuFaultException(ex.Fault with { MovemEffectiveAddress = address });
            }
        }

        private void ExecuteMovemTransfers(M68kDecodedEa ea, M68kOperandSize size, ushort registerMask,
            bool memoryToRegisters, uint address)
        {
            var mode = ea.Kind;
            if (!memoryToRegisters && mode == M68kJitEaKind.AddressPredecrement)
            {
                for (var bit = 0; bit < 16; bit++)
                {
                    if ((registerMask & (1 << bit)) == 0)
                    {
                        continue;
                    }

                    var register = 15 - bit;
                    address -= (uint)size;
                    var value = GetMovemPredecrementRegister(register, ea.Register, size);
                    WriteMemoryValue(address, value, size);
                }

                SetAddressRegister(ea.Register, address);
                AddCycles(8 + CountBits(registerMask) * (size == M68kOperandSize.Long ? 8 : 4));
                return;
            }

            var current = address;
            for (var register = 0; register < 16; register++)
            {
                if ((registerMask & (1 << register)) == 0)
                {
                    continue;
                }

                if (memoryToRegisters)
                {
                    var value = size == M68kOperandSize.Word
                        ? M68kCpuState.SignExtend(ReadMemoryValue(current, size), M68kOperandSize.Word)
                        : ReadMemoryValue(current, size);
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
                    var value = register < 8 ? State.D[register] : State.A[register - 8];
                    WriteMemoryValue(current, value, size);
                }

                current += (uint)size;
            }

            if (memoryToRegisters && ea.Kind == M68kJitEaKind.AddressPostincrement)
            {
                SetAddressRegister(ea.Register, current);
            }

            AddCycles(8 + CountBits(registerMask) * (size == M68kOperandSize.Long ? 8 : 4));
        }

        private uint GetMovemPredecrementRegister(int register, int baseRegister, M68kOperandSize size)
        {
            if (register < 8) return State.D[register];
            int addressRegister = register - 8;
            uint value = State.A[addressRegister];
            return _cpuModel == M68kJitCpuModel.M68040 && addressRegister == baseRegister
                ? unchecked(value - (uint)size)
                : value;
        }

        private void ExecuteMovep(
            M68kDecodedEa source,
            M68kDecodedEa destination,
            M68kOperandSize size,
            bool registerToMemory)
        {
            var address = ResolveEaAddress(registerToMemory ? destination : source, size, applySideEffects: false);
            if (registerToMemory)
            {
                var value = State.D[source.Register];
                if (size == M68kOperandSize.Long)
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
            else if (size == M68kOperandSize.Long)
            {
                State.D[destination.Register] =
                    ((uint)ReadByte(address) << 24) |
                    ((uint)ReadByte(unchecked(address + 2)) << 16) |
                    ((uint)ReadByte(unchecked(address + 4)) << 8) |
                    ReadByte(unchecked(address + 6));
            }
            else
            {
                var value = (ushort)((ReadByte(address) << 8) | ReadByte(unchecked(address + 2)));
                WriteDataRegister(destination.Register, value, M68kOperandSize.Word);
            }

            AddCycles(size == M68kOperandSize.Long ? 24 : 16);
        }

        private void ExecuteMovemTransfersForV2Batch(M68kDecodedEa ea, M68kOperandSize size, ushort registerMask,
            bool memoryToRegisters, uint address)
        {
            var mode = ea.Kind;
            if (!memoryToRegisters && mode == M68kJitEaKind.AddressPredecrement)
            {
                for (var bit = 0; bit < 16; bit++)
                {
                    if ((registerMask & (1 << bit)) == 0)
                    {
                        continue;
                    }

                    var register = 15 - bit;
                    address -= (uint)size;
                    var value = GetMovemPredecrementRegister(register, ea.Register, size);
                    WriteMemoryValueForV2Batch(address, value, size);
                }

                SetAddressRegister(ea.Register, address);
                AddCycles(8 + CountBits(registerMask) * (size == M68kOperandSize.Long ? 8 : 4));
                return;
            }

            var current = address;
            for (var register = 0; register < 16; register++)
            {
                if ((registerMask & (1 << register)) == 0)
                {
                    continue;
                }

                if (memoryToRegisters)
                {
                    var value = size == M68kOperandSize.Word
                        ? M68kCpuState.SignExtend(ReadMemoryValueForV2Batch(current, size), M68kOperandSize.Word)
                        : ReadMemoryValueForV2Batch(current, size);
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
                    var value = register < 8 ? State.D[register] : State.A[register - 8];
                    WriteMemoryValueForV2Batch(current, value, size);
                }

                current += (uint)size;
            }

            if (memoryToRegisters && ea.Kind == M68kJitEaKind.AddressPostincrement)
            {
                SetAddressRegister(ea.Register, current);
            }

            AddCycles(8 + CountBits(registerMask) * (size == M68kOperandSize.Long ? 8 : 4));
        }

        private bool TryLoadZeroWaitMovemLong(M68kDecodedEa ea, ushort registerMask)
        {
            if (_fastMemoryBus == null || !_hasStablePhysicalMapping ||
                !State.M68040Mmu.DirectIdentityAccessEnabled || registerMask == 0 ||
                ea.Kind is not (M68kJitEaKind.AddressIndirect or M68kJitEaKind.AddressPostincrement))
                return false;

            var transferred = System.Numerics.BitOperations.PopCount((uint)registerMask);
            var bytes = transferred * 4;
            var address = State.A[ea.Register];
            // The bulk path cannot represent a fault on a fragment of a
            // misaligned noncacheable longword (MC68040UM 7.3).
            if ((address & 3) != 0 || (ulong)address + (uint)bytes > 0x1_0000_0000UL ||
                !_fastMemoryBus.TryGetJitZeroWaitReadMemory(address, bytes, out var memory, out var offset, out _) ||
                memory == null || offset < 0 || offset > memory.Length - bytes ||
                !AreM68040PhysicalLongwordsMapped(address, bytes, M68kBusAccessKind.CpuDataRead))
            {
                return false;
            }

            var dataRegisters = State.D;
            var remaining = (uint)registerMask;
            while (remaining != 0)
            {
                var register = System.Numerics.BitOperations.TrailingZeroCount(remaining);
                remaining &= remaining - 1;
                var value = ReadDirectRamLong(memory, offset);
                if (register < 8)
                {
                    dataRegisters[register] = value;
                }
                else
                {
                    SetAddressRegister(register - 8, value);
                }
                offset += 4;
            }

            if (ea.Kind == M68kJitEaKind.AddressPostincrement)
                SetAddressRegister(ea.Register, address + (uint)bytes);
            AddCycles(8 + transferred * 8);
            return true;
        }

        private void ExecuteExt(int register, M68kOperandSize size)
        {
            if (size == M68kOperandSize.Word)
            {
                var value = M68kCpuState.SignExtend(State.D[register] & 0xFF, M68kOperandSize.Byte) & 0xFFFF;
                State.D[register] = (State.D[register] & 0xFFFF_0000) | value;
                SetLogicFlags(value, M68kOperandSize.Word);
            }
            else
            {
                var value = M68kCpuState.SignExtend(State.D[register] & 0xFFFF, M68kOperandSize.Word);
                State.D[register] = value;
                SetLogicFlags(value, M68kOperandSize.Long);
            }

            AddCycles(4);
        }

        private void ExecuteSwap(int register)
        {
            var value = State.D[register];
            State.D[register] = (value << 16) | ((value >> 16) & 0xFFFF);
            SetLogicFlags(State.D[register], M68kOperandSize.Long);
            AddCycles(4);
        }

        private void ExecuteExchange(int left, int right, int variant)
        {
            switch (variant)
            {
                case 0:
                    (State.D[left], State.D[right]) = (State.D[right], State.D[left]);
                    break;
                case 1:
                {
                    var value = State.A[left];
                    SetAddressRegister(left, State.A[right]);
                    SetAddressRegister(right, value);
                    break;
                }
                default:
                {
                    var value = State.D[left];
                    State.D[left] = State.A[right];
                    SetAddressRegister(right, value);
                    break;
                }
            }

            AddCycles(6);
        }

        private void ExecuteRegisterShift(int register, int quickValue, int variant, M68kOperandSize size)
        {
            var count = (variant & 8) != 0 ? (int)(State.D[quickValue] & 63) : quickValue;
            var type = variant & 3;
            var left = (variant & 4) != 0;
            var value = State.D[register] & M68kCpuState.Mask(size);
            var shifted = Shift(value, count, size, type, left);
            WriteDataRegister(register, shifted, size);
            AddCycles(M68kIntegerSemantics.GetRegisterShiftCycles(size, count));
        }

        private void ExecuteBitOperation(M68kDecodedEa ea, int bitValue, int operation, M68kOperandSize size, bool immediateBit)
        {
            uint resolvedAddress = 0;
            var memory = false;
            var value = operation == 0
                ? ReadEaValue(ea, size)
                : ReadEaForModify(ea, size, out resolvedAddress, out memory);
            var bit = ea.Kind == M68kJitEaKind.DataRegister ? bitValue & 31 : bitValue & 7;
            var mask = 1u << bit;
            State.SetFlag(M68kCpuState.Zero, (value & mask) == 0);
            if (operation == 0)
            {
                AddCycles(GetBitOperationCyclesForTiming(ea, operation, (uint)bitValue, immediateBit));
                return;
            }

            value = operation switch
            {
                1 => value ^ mask,
                2 => value & ~mask,
                _ => value | mask
            };
            WriteResolvedEa(ea, size, value, resolvedAddress, memory);
            AddCycles(GetBitOperationCyclesForTiming(ea, operation, (uint)bitValue, immediateBit));
        }

        private uint ReadEaValue(M68kDecodedEa ea, M68kOperandSize size)
        {
            return ea.Kind switch
            {
                M68kJitEaKind.DataRegister => State.D[ea.Register] & M68kCpuState.Mask(size),
                M68kJitEaKind.AddressRegister => size == M68kOperandSize.Word ? State.A[ea.Register] & 0xFFFF : State.A[ea.Register],
                M68kJitEaKind.Immediate => ea.Immediate & M68kCpuState.Mask(size),
                _ => ReadMemoryEa(ea, size, out _)
            };
        }

        private uint ReadEaForModify(M68kDecodedEa ea, M68kOperandSize size, out uint resolvedAddress, out bool memory)
        {
            if (ea.Kind == M68kJitEaKind.DataRegister)
            {
                resolvedAddress = 0;
                memory = false;
                return State.D[ea.Register] & M68kCpuState.Mask(size);
            }

            if (ea.Kind == M68kJitEaKind.AddressRegister)
            {
                resolvedAddress = 0;
                memory = false;
                return size == M68kOperandSize.Word ? State.A[ea.Register] & 0xFFFF : State.A[ea.Register];
            }

            memory = true;
            return ReadMemoryEa(ea, size, out resolvedAddress);
        }

        private uint ReadMemoryEa(M68kDecodedEa ea, M68kOperandSize size, out uint address)
        {
            bool deferAddressUpdate = _cpuModel == M68kJitCpuModel.M68040 &&
                (ea.Kind == M68kJitEaKind.AddressPostincrement ||
                 ea.Kind == M68kJitEaKind.AddressPredecrement && size == M68kOperandSize.Long);
            address = ResolveEaAddress(ea, size, applySideEffects: !deferAddressUpdate);
            if (deferAddressUpdate && ea.Kind == M68kJitEaKind.AddressPredecrement)
                address = unchecked(address - AddressIncrement(ea.Register, size));
            var value = ReadMemoryValue(address, size);
            if (deferAddressUpdate)
                SetAddressRegister(ea.Register, ea.Kind == M68kJitEaKind.AddressPostincrement
                    ? unchecked(address + AddressIncrement(ea.Register, size)) : address);
            return value;
        }

        private void WriteResolvedEa(M68kDecodedEa ea, M68kOperandSize size, uint value, uint resolvedAddress, bool memory)
        {
            if (memory)
            {
                WriteMemoryValue(resolvedAddress, value, size);
                return;
            }

            WriteEaValue(ea, size, value);
        }

        private void WriteEaValue(M68kDecodedEa ea, M68kOperandSize size, uint value)
        {
            value &= M68kCpuState.Mask(size);
            switch (ea.Kind)
            {
                case M68kJitEaKind.DataRegister:
                    WriteDataRegister(ea.Register, value, size);
                    return;
                case M68kJitEaKind.AddressRegister:
                    SetAddressRegister(
                        ea.Register,
                        size == M68kOperandSize.Word ? M68kCpuState.SignExtend(value, M68kOperandSize.Word) : value);
                    return;
                default:
                    WriteMemoryValue(ResolveEaAddress(ea, size, applySideEffects: true), value, size);
                    return;
            }
        }

        private uint ResolveEaAddress(M68kDecodedEa ea, M68kOperandSize size, bool applySideEffects)
        {
            return ea.Kind switch
            {
                M68kJitEaKind.AddressIndirect => State.A[ea.Register],
                M68kJitEaKind.AddressPostincrement => ResolvePostincrement(ea.Register, size, applySideEffects),
                M68kJitEaKind.AddressPredecrement => ResolvePredecrement(ea.Register, size, applySideEffects),
                M68kJitEaKind.AddressDisplacement => unchecked((uint)(State.A[ea.Register] + (short)ea.Extension0)),
                M68kJitEaKind.AddressIndex => unchecked((uint)(State.A[ea.Register] + ResolveIndex(ea.Extension0) + (sbyte)(ea.Extension0 & 0xFF))),
                M68kJitEaKind.AbsoluteWord => unchecked((uint)(short)ea.Extension0),
                M68kJitEaKind.AbsoluteLong => ((uint)ea.Extension0 << 16) | ea.Extension1,
                M68kJitEaKind.PcDisplacement => unchecked((uint)(ea.ExtensionAddress + (short)ea.Extension0)),
                M68kJitEaKind.PcIndex => unchecked((uint)(ea.ExtensionAddress + ResolveIndex(ea.Extension0) + (sbyte)(ea.Extension0 & 0xFF))),
                _ => throw new M68kEmulationException("MC68000 JIT effective address is not memory-addressable.")
            };
        }

        private uint ResolvePostincrement(int register, M68kOperandSize size, bool applySideEffects)
        {
            var address = State.A[register];
            if (applySideEffects)
            {
                SetAddressRegister(register, address + AddressIncrement(register, size));
            }

            return address;
        }

        private uint ResolvePredecrement(int register, M68kOperandSize size, bool applySideEffects)
        {
            if (applySideEffects)
            {
                SetAddressRegister(register, State.A[register] - AddressIncrement(register, size));
            }

            return State.A[register];
        }

        private uint ResolveIndex(ushort extension)
            => _cpuModel == M68kJitCpuModel.M68040
                ? M68kIntegerSemantics.CalculateM68020BriefIndexedIndexValue(extension, State.D, State.A)
                : M68kIntegerSemantics.CalculateM68000BriefIndexValue(extension, State.D, State.A);

        private uint ReadMemoryValue(uint address, M68kOperandSize size)
        {
            return size switch
            {
                M68kOperandSize.Byte => ReadByte(address),
                M68kOperandSize.Word => ReadWord(address),
                _ => ReadLong(address)
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryReadM68040DirectRamByte(ref long cycles, uint address, out uint value)
        {
            if (!TryResolveM68040DirectRam(address, 1, out var memory, out var offset, out var kind))
            {
                _counters.M68040DirectRamReadMisses++;
                value = 0;
                return false;
            }

            value = memory[offset];
            RecordM68040DirectRamRead(ref cycles, kind, M68kOperandSize.Byte);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryReadM68040DirectRamWord(ref long cycles, uint address, out uint value)
        {
            if ((address & 1) != 0 ||
                !TryResolveM68040DirectRam(address, 2, out var memory, out var offset, out var kind))
            {
                _counters.M68040DirectRamReadMisses++;
                value = 0;
                return false;
            }

            value = ReadDirectRamWord(memory, offset);
            RecordM68040DirectRamRead(ref cycles, kind, M68kOperandSize.Word);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryReadM68040DirectRamLong(ref long cycles, uint address, out uint value)
        {
            if ((address & 3) != 0 ||
                !TryResolveM68040DirectRam(address, 4, out var memory, out var offset, out var kind))
            {
                _counters.M68040DirectRamReadMisses++;
                value = 0;
                return false;
            }

            value = ReadDirectRamLong(memory, offset);
            RecordM68040DirectRamRead(ref cycles, kind, M68kOperandSize.Long);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryWriteM68040DirectRamByte(ref long cycles, uint address, uint value)
        {
            if (!TryResolveM68040DirectRam(address, 1, out var memory, out var offset, out var kind))
            {
                _counters.M68040DirectRamWriteMisses++;
                return false;
            }

            memory[offset] = (byte)value;
            RecordM68040DirectRamWrite(ref cycles, kind, M68kOperandSize.Byte, address, 1);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryWriteM68040DirectRamWord(ref long cycles, uint address, uint value)
        {
            if ((address & 1) != 0 ||
                !TryResolveM68040DirectRam(address, 2, out var memory, out var offset, out var kind))
            {
                _counters.M68040DirectRamWriteMisses++;
                return false;
            }

            WriteDirectRamWord(memory, offset, (ushort)value);
            RecordM68040DirectRamWrite(ref cycles, kind, M68kOperandSize.Word, address, 2);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryWriteM68040DirectRamLong(ref long cycles, uint address, uint value)
        {
            if ((address & 3) != 0 ||
                !TryResolveM68040DirectRam(address, 4, out var memory, out var offset, out var kind))
            {
                _counters.M68040DirectRamWriteMisses++;
                return false;
            }

            WriteDirectRamLong(memory, offset, value);
            RecordM68040DirectRamWrite(ref cycles, kind, M68kOperandSize.Long, address, 4);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryResolveM68040DirectRam(
            uint address,
            int byteCount,
            out byte[] memory,
            out int offset,
            out M68kJitDirectRamBankKind kind)
        {
            var map = _directRamMap;
            if (_directRamBus == null ||
                !map.IsValid)
            {
                memory = null!;
                offset = 0;
                kind = M68kJitDirectRamBankKind.None;
                return false;
            }

            var bankShift = map.BankShift;
            var bankSize = 1 << bankShift;
            var inBank = (int)(address & (uint)(bankSize - 1));
            if (inBank > bankSize - byteCount)
            {
                memory = null!;
                offset = 0;
                kind = M68kJitDirectRamBankKind.None;
                return false;
            }

            var bank = (int)(address >> bankShift);
            if ((uint)bank >= (uint)map.BankKinds.Length)
            {
                memory = null!;
                offset = 0;
                kind = M68kJitDirectRamBankKind.None;
                return false;
            }

            kind = (M68kJitDirectRamBankKind)map.BankKinds[bank];
            memory = kind switch
            {
                M68kJitDirectRamBankKind.PseudoFast => map.PseudoFastMemory,
                M68kJitDirectRamBankKind.RealFast => map.RealFastMemory,
                _ => null!
            };
            offset = map.BankOffsets[bank] + inBank;
            return memory != null &&
                memory.Length >= byteCount &&
                (uint)offset <= (uint)(memory.Length - byteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RecordM68040DirectRamRead(
            ref long cycles,
            M68kJitDirectRamBankKind kind,
            M68kOperandSize size)
        {
            if (kind == M68kJitDirectRamBankKind.PseudoFast)
            {
                _counters.M68040DirectPseudoFastReads++;
                RecordM68040DirectPseudoFastAccess(ref cycles, size);
                return;
            }

            _counters.M68040DirectRealFastReads++;
            _counters.V2ZeroWaitReadRealFast++;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RecordM68040DirectRamWrite(
            ref long cycles,
            M68kJitDirectRamBankKind kind,
            M68kOperandSize size,
            uint address,
            int byteCount)
        {
            if (kind == M68kJitDirectRamBankKind.PseudoFast)
            {
                _counters.M68040DirectPseudoFastWrites++;
                RecordM68040DirectPseudoFastAccess(ref cycles, size);
            }
            else
            {
                _counters.M68040DirectRealFastWrites++;
                _counters.V2ZeroWaitWriteRealFast++;
            }

            RecordM68040DirectRamDirtyRange(address, byteCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RecordM68040DirectPseudoFastAccess(ref long cycles, M68kOperandSize size)
        {
            var count = _directPseudoFastAccessCount;
            if (count == 0)
            {
                _directPseudoFastLongAccessBits = 0;
            }

            _directPseudoFastRequestedCycles[count] = cycles;
            if (size == M68kOperandSize.Long)
            {
                _directPseudoFastLongAccessBits |= 1UL << count;
            }

            count++;
            _directPseudoFastAccessCount = count;
            if (count == 64)
            {
                FlushM68040DirectPseudoFastTiming(ref cycles);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RecordM68040DirectRamDirtyRange(uint address, int byteCount)
        {
            var end = address + (uint)byteCount;
            if (_directRamWritePending)
            {
                var page = address & ~(uint)(CodeGenerationPageSize - 1);
                var pendingPage = _directRamWriteStart & ~(uint)(CodeGenerationPageSize - 1);
                if (page == pendingPage && end <= page + CodeGenerationPageSize)
                {
                    _directRamWriteStart = Math.Min(_directRamWriteStart, address);
                    _directRamWriteEnd = Math.Max(_directRamWriteEnd, end);
                    return;
                }

                FlushM68040DirectRamWrite();
            }

            _directRamWritePending = true;
            _directRamWriteStart = address;
            _directRamWriteEnd = end;
        }

        private void FlushM68040DirectRamWork(ref long cycles)
        {
            FlushM68040DirectPseudoFastTiming(ref cycles);
            FlushM68040DirectRamWrite();
        }

        private void FlushM68040DirectRamWork()
        {
            var cycles = State.Cycles;
            FlushM68040DirectRamWork(ref cycles);
            if (State.Cycles < cycles)
            {
                State.Cycles = cycles;
            }
        }

        private void FlushM68040DirectPseudoFastTiming(ref long cycles)
        {
            var count = _directPseudoFastAccessCount;
            if (count == 0 || _directRamBus == null)
            {
                return;
            }

            var accumulatedDelay = 0L;
            for (var index = 0; index < count; index++)
            {
                var requestCycle = _directPseudoFastRequestedCycles[index] + accumulatedDelay;
                var nominalRequestCycle = requestCycle;
                _directRamBus.ReplayJitPseudoFastAccesses(
                    ref requestCycle,
                    accessCount: 1,
                    longAccessBits: (_directPseudoFastLongAccessBits >> index) & 1UL);
                accumulatedDelay += requestCycle - nominalRequestCycle;
            }

            cycles += accumulatedDelay;
            _directPseudoFastAccessCount = 0;
            _directPseudoFastLongAccessBits = 0;
            _counters.M68040DirectPseudoFastTimingFlushes++;
        }

        private void FlushM68040DirectRamWrite()
        {
            if (!_directRamWritePending || _directRamBus == null)
            {
                return;
            }

            var start = _directRamWriteStart;
            var byteCount = checked((int)(_directRamWriteEnd - start));
            _directRamWritePending = false;
            _directRamWriteStart = 0;
            _directRamWriteEnd = 0;
            _directRamBus.CompleteJitDirectRamWrite(start, byteCount);
            _counters.M68040DirectRamWriteCompletionFlushes++;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ushort ReadDirectRamWord(byte[] memory, int offset)
        {
            ref var source = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(memory), offset);
            var value = Unsafe.ReadUnaligned<ushort>(ref source);
            return BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint ReadDirectRamLong(byte[] memory, int offset)
        {
            ref var source = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(memory), offset);
            var value = Unsafe.ReadUnaligned<uint>(ref source);
            return BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteDirectRamWord(byte[] memory, int offset, ushort value)
        {
            if (BitConverter.IsLittleEndian)
            {
                value = BinaryPrimitives.ReverseEndianness(value);
            }

            ref var destination = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(memory), offset);
            Unsafe.WriteUnaligned(ref destination, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteDirectRamLong(byte[] memory, int offset, uint value)
        {
            if (BitConverter.IsLittleEndian)
            {
                value = BinaryPrimitives.ReverseEndianness(value);
            }

            ref var destination = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(memory), offset);
            Unsafe.WriteUnaligned(ref destination, value);
        }

        private uint ReadMemoryValueForV2Batch(uint address, M68kOperandSize size)
        {
            if (size == M68kOperandSize.Long && (address & 3) != 0 && _fallback is M68040Interpreter accelerator)
                return ReadCompiledMisalignedLongword(accelerator, address);

            address = TranslateM68040DataAddress(address, write: false, size);
            if (TryReadM68040MaxSpeedCiaAPortA(address, size, out var ciaValue))
            {
                return ciaValue;
            }

            if (_amigaBus != null && _amigaBus.TryReadJitZeroWaitMemory(address, size, out var value))
            {
                return value;
            }

            return ReadPhysicalMemoryValue(address, size);
        }

        private uint ReadMemoryValueForV2BatchSlow(uint address, M68kOperandSize size)
        {
            address = TranslateM68040DataAddress(address, write: false, size);
            if (TryReadM68040MaxSpeedCiaAPortA(address, size, out var value))
            {
                return value;
            }

            return ReadPhysicalMemoryValue(address, size);
        }

        private uint ReadMemoryValueForV2BatchSlowRef(ref long cycles, uint address, M68kOperandSize size)
        {
            if (size == M68kOperandSize.Long && (address & 3) != 0 && _fallback is M68040Interpreter accelerator)
                return accelerator.LogicalBus.ReadLong(address, ref cycles, M68kBusAccessKind.CpuDataRead);

            address = TranslateM68040DataAddress(address, write: false, size);
            if (TryReadM68040MaxSpeedCiaAPortA(address, size, out var value))
            {
                return value;
            }

            if (_minimalCycleTiming &&
                _amigaBus != null &&
                _amigaBus.TryReadJitZeroWaitMemory(address, size, out var fastValue))
            {
                return fastValue;
            }

            if (_cpuModel == M68kJitCpuModel.M68040 &&
                size != M68kOperandSize.Byte &&
                (address & 1) != 0)
            {
                return size == M68kOperandSize.Word
                    ? _bus.ReadWord(address, ref cycles, M68kBusAccessKind.CpuDataRead)
                    : _bus.ReadLong(address, ref cycles, M68kBusAccessKind.CpuDataRead);
            }

            if (_amigaBus != null)
            {
                return _amigaBus.ReadJitSlotAwareMemory(ref cycles, address, size);
            }

            if (size == M68kOperandSize.Byte)
            {
                return _bus.ReadByte(address, ref cycles, M68kBusAccessKind.CpuDataRead);
            }

            if ((address & 1) != 0)
            {
                throw new M68kEmulationException(
                    size == M68kOperandSize.Word
                        ? $"Odd MC68000 word read at 0x{address:X8}."
                        : $"Odd MC68000 long read at 0x{address:X8}.");
            }

            return size == M68kOperandSize.Word
                ? _bus.ReadWord(address, ref cycles, M68kBusAccessKind.CpuDataRead)
                : _bus.ReadLong(address, ref cycles, M68kBusAccessKind.CpuDataRead);
        }

        private uint ReadM68000MemoryValueForV2BatchSlowRefByte(ref long cycles, uint address)
        {
            address = Normalize(address);
            if (_minimalCycleTiming &&
                _amigaBus != null &&
                _amigaBus.TryReadJitZeroWaitMemory(address, M68kOperandSize.Byte, out var fastValue))
            {
                return fastValue;
            }

            if (_amigaBus != null)
            {
                return _amigaBus.ReadJitSlotAwareMemory(ref cycles, address, M68kOperandSize.Byte);
            }

            return _bus.ReadByte(address, ref cycles, M68kBusAccessKind.CpuDataRead);
        }

        private uint ReadM68000MemoryValueForV2BatchSlowRefWord(ref long cycles, uint address)
        {
            address = Normalize(address);
            if (_minimalCycleTiming &&
                _amigaBus != null &&
                _amigaBus.TryReadJitZeroWaitMemory(address, M68kOperandSize.Word, out var fastValue))
            {
                return fastValue;
            }

            if (_amigaBus != null)
            {
                return _amigaBus.ReadJitSlotAwareMemory(ref cycles, address, M68kOperandSize.Word);
            }

            if ((address & 1) != 0)
            {
                throw new M68kEmulationException($"Odd MC68000 word read at 0x{address:X8}.");
            }

            return _bus.ReadWord(address, ref cycles, M68kBusAccessKind.CpuDataRead);
        }

        private uint ReadM68000MemoryValueForV2BatchSlowRefLong(ref long cycles, uint address)
        {
            address = Normalize(address);
            if (_minimalCycleTiming &&
                _amigaBus != null &&
                _amigaBus.TryReadJitZeroWaitMemory(address, M68kOperandSize.Long, out var fastValue))
            {
                return fastValue;
            }

            if (_amigaBus != null)
            {
                return _amigaBus.ReadJitSlotAwareMemory(ref cycles, address, M68kOperandSize.Long);
            }

            if ((address & 1) != 0)
            {
                throw new M68kEmulationException($"Odd MC68000 long read at 0x{address:X8}.");
            }

            return _bus.ReadLong(address, ref cycles, M68kBusAccessKind.CpuDataRead);
        }

        private void WriteMemoryValueForV2Batch(uint address, uint value, M68kOperandSize size)
        {
            if (size == M68kOperandSize.Long && (address & 3) != 0 && _fallback is M68040Interpreter accelerator)
            {
                WriteCompiledMisalignedLongword(accelerator, address, value);
                return;
            }

            address = TranslateM68040DataAddress(address, write: true, size, value);
            if (TryWriteM68040MaxSpeedCiaAPortA(address, value, size))
            {
                return;
            }

            if (TryWriteM68040MaxSpeedColorRegister(address, value, size, State.Cycles))
            {
                return;
            }

            if (_amigaBus != null && _amigaBus.TryWriteJitZeroWaitMemory(address, value, size))
            {
                return;
            }

            WritePhysicalMemoryValue(address, value, size);
        }

        private void WriteMemoryValueForV2BatchSlowRef(ref long cycles, uint address, uint value, M68kOperandSize size)
        {
            if (size == M68kOperandSize.Long && (address & 3) != 0 && _fallback is M68040Interpreter accelerator)
            {
                accelerator.LogicalBus.WriteLong(address, value, ref cycles, M68kBusAccessKind.CpuDataWrite);
                return;
            }

            address = TranslateM68040DataAddress(address, write: true, size, value);
            if (TryWriteM68040MaxSpeedCiaAPortA(address, value, size))
            {
                return;
            }

            if (_minimalCycleTiming &&
                _amigaBus != null &&
                _amigaBus.TryWriteJitZeroWaitMemory(address, value, size))
            {
                return;
            }

            if (_cpuModel == M68kJitCpuModel.M68040 &&
                size != M68kOperandSize.Byte &&
                (address & 1) != 0)
            {
                if (size == M68kOperandSize.Word)
                {
                    _bus.WriteWord(address, (ushort)value, ref cycles, M68kBusAccessKind.CpuDataWrite);
                }
                else
                {
                    _bus.WriteLong(address, value, ref cycles, M68kBusAccessKind.CpuDataWrite);
                }

                return;
            }

            if (_amigaBus != null)
            {
                _amigaBus.WriteJitSlotAwareMemory(ref cycles, address, value, size);
                return;
            }

            if (size == M68kOperandSize.Byte)
            {
                _bus.WriteByte(address, (byte)value, ref cycles, M68kBusAccessKind.CpuDataWrite);
                return;
            }

            if ((address & 1) != 0)
            {
                throw new M68kEmulationException(
                    size == M68kOperandSize.Word
                        ? $"Odd MC68000 word write at 0x{address:X8}."
                        : $"Odd MC68000 long write at 0x{address:X8}.");
            }

            if (size == M68kOperandSize.Word)
            {
                _bus.WriteWord(address, (ushort)value, ref cycles, M68kBusAccessKind.CpuDataWrite);
            }
            else
            {
                _bus.WriteLong(address, value, ref cycles, M68kBusAccessKind.CpuDataWrite);
            }
        }

        private void WriteM68000MemoryValueForV2BatchSlowRefByte(ref long cycles, uint address, uint value)
        {
            address = Normalize(address);
            if (_minimalCycleTiming &&
                _amigaBus != null &&
                _amigaBus.TryWriteJitZeroWaitMemory(address, value, M68kOperandSize.Byte))
            {
                return;
            }

            if (_amigaBus != null)
            {
                _amigaBus.WriteJitSlotAwareMemory(ref cycles, address, value, M68kOperandSize.Byte);
                return;
            }

            _bus.WriteByte(address, (byte)value, ref cycles, M68kBusAccessKind.CpuDataWrite);
        }

        private void WriteM68000MemoryValueForV2BatchSlowRefWord(ref long cycles, uint address, uint value)
        {
            address = Normalize(address);
            if (_minimalCycleTiming &&
                _amigaBus != null &&
                _amigaBus.TryWriteJitZeroWaitMemory(address, value, M68kOperandSize.Word))
            {
                return;
            }

            if (_amigaBus != null)
            {
                _amigaBus.WriteJitSlotAwareMemory(ref cycles, address, value, M68kOperandSize.Word);
                return;
            }

            if ((address & 1) != 0)
            {
                throw new M68kEmulationException($"Odd MC68000 word write at 0x{address:X8}.");
            }

            _bus.WriteWord(address, (ushort)value, ref cycles, M68kBusAccessKind.CpuDataWrite);
        }

        private void WriteM68000MemoryValueForV2BatchSlowRefLong(ref long cycles, uint address, uint value)
        {
            address = Normalize(address);
            if (_minimalCycleTiming &&
                _amigaBus != null &&
                _amigaBus.TryWriteJitZeroWaitMemory(address, value, M68kOperandSize.Long))
            {
                return;
            }

            if (_amigaBus != null)
            {
                _amigaBus.WriteJitSlotAwareMemory(ref cycles, address, value, M68kOperandSize.Long);
                return;
            }

            if ((address & 1) != 0)
            {
                throw new M68kEmulationException($"Odd MC68000 long write at 0x{address:X8}.");
            }

            _bus.WriteLong(address, value, ref cycles, M68kBusAccessKind.CpuDataWrite);
        }

        private void WriteMemoryValue(uint address, uint value, M68kOperandSize size)
        {
            if (size == M68kOperandSize.Byte)
            {
                WriteByte(address, (byte)value);
            }
            else if (size == M68kOperandSize.Word)
            {
                WriteWord(address, (ushort)value);
            }
            else
            {
                WriteLong(address, value);
            }
        }

        private uint ReadPhysicalMemoryValue(uint address, M68kOperandSize size)
        {
            return size switch
            {
                M68kOperandSize.Byte => ReadPhysicalByte(address, M68kBusAccessKind.CpuDataRead),
                M68kOperandSize.Word => ReadPhysicalWord(address, M68kBusAccessKind.CpuDataRead),
                _ => ReadPhysicalLong(address, M68kBusAccessKind.CpuDataRead)
            };
        }

        private void WritePhysicalMemoryValue(uint address, uint value, M68kOperandSize size)
        {
            if (size == M68kOperandSize.Byte)
            {
                WritePhysicalByte(address, (byte)value, M68kBusAccessKind.CpuDataWrite);
            }
            else if (size == M68kOperandSize.Word)
            {
                WritePhysicalWord(address, (ushort)value, M68kBusAccessKind.CpuDataWrite);
            }
            else
            {
                WritePhysicalLong(address, value, M68kBusAccessKind.CpuDataWrite);
            }
        }

        private bool TryReadM68040MaxSpeedCiaAPortA(uint physicalAddress, M68kOperandSize size, out uint value)
        {
            if (!CanUseM68040MaxSpeedCiaAPortA(physicalAddress, size))
            {
                value = 0;
                return false;
            }

            return _amigaBus!.TryReadJitMaxSpeedDeviceRegister(physicalAddress, size, out value);
        }

        private bool TryWriteM68040MaxSpeedCiaAPortA(uint physicalAddress, uint value, M68kOperandSize size)
        {
            if (!CanUseM68040MaxSpeedCiaAPortA(physicalAddress, size))
            {
                return false;
            }

            return _amigaBus!.TryWriteJitMaxSpeedColorRegister(physicalAddress, value, size, State.Cycles);
        }

        private bool TryWriteM68040MaxSpeedColorRegister(
            uint physicalAddress,
            uint value,
            M68kOperandSize size,
            long cycle)
        {
            return _cpuModel == M68kJitCpuModel.M68040 &&
                _minimalCycleTiming &&
                _amigaBus != null &&
                _amigaBus.TryWriteJitMaxSpeedColorRegister(physicalAddress, value, size, cycle);
        }

        private bool TryReadM68040MaxSpeedZeroWaitMemory(uint physicalAddress, M68kOperandSize size, out uint value)
        {
            if (_cpuModel != M68kJitCpuModel.M68040 ||
                !_minimalCycleTiming ||
                _amigaBus == null)
            {
                value = 0;
                return false;
            }

            return _amigaBus.TryReadJitZeroWaitMemory(physicalAddress, size, out value);
        }

        private bool TryWriteM68040MaxSpeedZeroWaitMemory(uint physicalAddress, uint value, M68kOperandSize size)
            => _cpuModel == M68kJitCpuModel.M68040 &&
                _minimalCycleTiming &&
                _amigaBus != null &&
                _amigaBus.TryWriteJitZeroWaitMemory(physicalAddress, value, size);

        private bool CanUseM68040MaxSpeedCiaAPortA(uint physicalAddress, M68kOperandSize size)
            => _cpuModel == M68kJitCpuModel.M68040 &&
                _minimalCycleTiming &&
                _amigaBus != null &&
                size == M68kOperandSize.Byte &&
                physicalAddress == 0x00BF_E001u;

        private uint TranslateM68040DataAddress(uint address, bool write)
            => TranslateM68040DataAddress(address, write, M68kOperandSize.Byte);

        private uint TranslateM68040DataAddress(uint address, bool write, M68kOperandSize size, uint? writeValue = null)
            => TranslateM68040MemoryAddress(
                address,
                write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead,
                write,
                (int)size, writeValue);

        private bool CanBypassM68040DataTranslation(uint address, bool write, int statusRegister)
            => State.M68040Mmu.CanBypassTranslation(
                address,
                write ? M68kBusAccessKind.CpuDataWrite : M68kBusAccessKind.CpuDataRead,
                write,
                (statusRegister & M68kCpuState.Supervisor) != 0);

        private uint TranslateM68040MemoryAddress(uint address, M68kBusAccessKind accessKind, bool write)
            => TranslateM68040MemoryAddress(address, accessKind, write, byteCount: 1);

        private uint TranslateM68040MemoryAddress(uint address, M68kBusAccessKind accessKind, bool write, int byteCount,
            uint? writeValue = null)
        {
            if (_cpuModel != M68kJitCpuModel.M68040)
            {
                return Normalize(address);
            }

            if (TryTranslateM68040Address(address, accessKind, write, byteCount, out var physical, out var fault))
            {
                return physical;
            }

            var stackedProgramCounter = accessKind == M68kBusAccessKind.CpuInstructionFetch
                ? address
                : State.LastInstructionProgramCounter;
            throw new M68040MmuFaultException(fault with
            { StackedProgramCounter = stackedProgramCounter, ByteCount = byteCount, WriteValue = writeValue });
        }

        private byte ReadByte(uint address, M68kBusAccessKind accessKind = M68kBusAccessKind.CpuDataRead)
        {
            if (_fallback is M68040Interpreter accelerator && accessKind == M68kBusAccessKind.CpuDataRead)
            {
                var value = accelerator._timedBus.ReadByte(address, accessKind);
                // The fixed-cycle accelerator retires one cycle after its blocking read.
                if (_compiledInstructionCycleFloorActive && _minimalCycleTiming)
                    _compiledInstructionPreviousCycle = Math.Max(_compiledInstructionPreviousCycle, State.Cycles);
                return value;
            }

            address = TranslateM68040MemoryAddress(address, accessKind, write: false, byteCount: 1);
            return ReadPhysicalByte(address, accessKind);
        }

        private byte ReadPhysicalByte(uint address, M68kBusAccessKind accessKind)
        {
            if (accessKind != M68kBusAccessKind.CpuInstructionFetch &&
                TryReadM68040MaxSpeedCiaAPortA(address, M68kOperandSize.Byte, out var ciaValue))
            {
                return (byte)ciaValue;
            }

            if (accessKind != M68kBusAccessKind.CpuInstructionFetch &&
                TryReadM68040MaxSpeedZeroWaitMemory(address, M68kOperandSize.Byte, out var fastValue))
            {
                return (byte)fastValue;
            }

            var cycle = State.Cycles;
            var value = _bus.ReadByte(address, ref cycle, accessKind);
            State.Cycles = cycle;
            return value;
        }

        private ushort ReadWord(uint address, M68kBusAccessKind accessKind = M68kBusAccessKind.CpuDataRead)
        {
            if (_cpuModel == M68kJitCpuModel.M68000 && (address & 1) != 0)
            {
                throw new M68kEmulationException($"Odd MC68000 word read at 0x{address:X8}.");
            }

            address = TranslateM68040MemoryAddress(address, accessKind, write: false, byteCount: 2);
            return ReadPhysicalWord(address, accessKind);
        }

        private ushort ReadPhysicalWord(uint address, M68kBusAccessKind accessKind)
        {
            if (accessKind != M68kBusAccessKind.CpuInstructionFetch &&
                TryReadM68040MaxSpeedZeroWaitMemory(address, M68kOperandSize.Word, out var fastValue))
            {
                return (ushort)fastValue;
            }

            var cycle = State.Cycles;
            var value = _bus.ReadWord(address, ref cycle, accessKind);
            State.Cycles = cycle;
            return value;
        }

        private uint ReadCompiledMisalignedLongword(M68040Interpreter accelerator, uint address)
        {
            var cycles = State.Cycles;
            try
            {
                return accelerator.LogicalBus.ReadLong(address, ref cycles, M68kBusAccessKind.CpuDataRead);
            }
            finally
            {
                State.Cycles = cycles;
            }
        }

        private void WriteCompiledMisalignedLongword(M68040Interpreter accelerator, uint address, uint value)
        {
            var cycles = State.Cycles;
            try
            {
                accelerator.LogicalBus.WriteLong(address, value, ref cycles, M68kBusAccessKind.CpuDataWrite);
            }
            finally
            {
                State.Cycles = cycles;
            }
        }

        private uint ReadLong(uint address)
        {
            if ((address & 3) != 0 && _fallback is M68040Interpreter accelerator)
                return ReadCompiledMisalignedLongword(accelerator, address);

            if (_cpuModel == M68kJitCpuModel.M68000 && (address & 1) != 0)
            {
                throw new M68kEmulationException($"Odd MC68000 long read at 0x{address:X8}.");
            }

            address = TranslateM68040MemoryAddress(
                address,
                M68kBusAccessKind.CpuDataRead,
                write: false,
                byteCount: 4);
            return ReadPhysicalLong(address, M68kBusAccessKind.CpuDataRead);
        }

        private uint ReadPhysicalLong(uint address, M68kBusAccessKind accessKind)
        {
            if (accessKind != M68kBusAccessKind.CpuInstructionFetch &&
                TryReadM68040MaxSpeedZeroWaitMemory(address, M68kOperandSize.Long, out var fastValue))
            {
                return fastValue;
            }

            var cycle = State.Cycles;
            var value = _bus.ReadLong(address, ref cycle, accessKind);
            State.Cycles = cycle;
            return value;
        }

        private void WriteByte(uint address, byte value)
        {
            if (_fallback is M68040Interpreter accelerator)
            {
                accelerator._timedBus.WriteByte(address, value, M68kBusAccessKind.CpuDataWrite);
                return;
            }

            address = TranslateM68040MemoryAddress(
                address,
                M68kBusAccessKind.CpuDataWrite,
                write: true,
                byteCount: 1);
            WritePhysicalByte(address, value, M68kBusAccessKind.CpuDataWrite);
        }

        private void WritePhysicalByte(uint address, byte value, M68kBusAccessKind accessKind)
        {
            if (TryWriteM68040MaxSpeedCiaAPortA(address, value, M68kOperandSize.Byte))
            {
                return;
            }

            if (TryWriteM68040MaxSpeedZeroWaitMemory(address, value, M68kOperandSize.Byte))
            {
                return;
            }

            var cycle = State.Cycles;
            _bus.WriteByte(address, value, ref cycle, accessKind);
            State.Cycles = cycle;
        }

        private void WriteWord(uint address, ushort value)
        {
            if (_cpuModel == M68kJitCpuModel.M68000 && (address & 1) != 0)
            {
                throw new M68kEmulationException($"Odd MC68000 word write at 0x{address:X8}.");
            }

            address = TranslateM68040MemoryAddress(
                address,
                M68kBusAccessKind.CpuDataWrite,
                write: true,
                byteCount: 2, writeValue: value);
            WritePhysicalWord(address, value, M68kBusAccessKind.CpuDataWrite);
        }

        private void WritePhysicalWord(uint address, ushort value, M68kBusAccessKind accessKind)
        {
            if (TryWriteM68040MaxSpeedColorRegister(address, value, M68kOperandSize.Word, State.Cycles))
            {
                return;
            }

            if (TryWriteM68040MaxSpeedZeroWaitMemory(address, value, M68kOperandSize.Word))
            {
                return;
            }

            var cycle = State.Cycles;
            _bus.WriteWord(address, value, ref cycle, accessKind);
            State.Cycles = cycle;
        }

        private void WriteLong(uint address, uint value)
        {
            if ((address & 3) != 0 && _fallback is M68040Interpreter accelerator)
            {
                WriteCompiledMisalignedLongword(accelerator, address, value);
                return;
            }

            if (_cpuModel == M68kJitCpuModel.M68000 && (address & 1) != 0)
            {
                throw new M68kEmulationException($"Odd MC68000 long write at 0x{address:X8}.");
            }

            address = TranslateM68040MemoryAddress(
                address,
                M68kBusAccessKind.CpuDataWrite,
                write: true,
                byteCount: 4, writeValue: value);
            WritePhysicalLong(address, value, M68kBusAccessKind.CpuDataWrite);
        }

        private void WritePhysicalLong(uint address, uint value, M68kBusAccessKind accessKind)
        {
            if (TryWriteM68040MaxSpeedZeroWaitMemory(address, value, M68kOperandSize.Long))
            {
                return;
            }

            var cycle = State.Cycles;
            _bus.WriteLong(address, value, ref cycle, accessKind);
            State.Cycles = cycle;
        }

        private void PushWord(ushort value)
        {
            State.SetActiveStackPointer(State.A[7] - 2);
            WriteWord(State.A[7], value);
        }

        private void PushLong(uint value)
        {
            State.SetActiveStackPointer(State.A[7] - 4);
            if (_fallback is M68040Interpreter accelerator)
                accelerator._timedBus.WriteLong(State.A[7], value, M68kBusAccessKind.CpuDataWrite);
            else
                WriteLongDescending(State.A[7], value);
        }

        private void PushBranchReturnAddress(uint value, uint target)
        {
            if (_cpuModel != M68kJitCpuModel.M68000)
            {
                if (_fallback is M68040Interpreter accelerator)
                    accelerator.PushInstructionStackLong(value, target, changesFlow: true);
                else
                    PushLong(value);
                return;
            }

            State.SetActiveStackPointer(State.A[7] - 4);
            WriteWord(State.A[7], (ushort)(value >> 16));
            WriteWord(State.A[7] + 2, (ushort)value);
        }

        private bool TryReadUncachedLeafReturn(uint target, uint stack, out uint returnAddress)
        {
            returnAddress = 0;
            if (InstructionCacheEnabled || _fastMemoryBus == null || _jitBus == null || !_hasStablePhysicalMapping ||
                (target & 1) != 0 || !State.M68040Mmu.DirectIdentityAccessEnabled ||
                !_jitBus.IsJitCodeAddress(target, 2, M68kBusAccessKind.CpuInstructionFetch) ||
                !IsM68040PhysicalAddressMapped(target, 2, M68kBusAccessKind.CpuInstructionFetch) ||
                !_fastMemoryBus.TryReadJitZeroWaitMemory(target, M68kOperandSize.Word, out var opcode) ||
                opcode != 0x4E75)
            {
                return false;
            }

            return TryPullZeroWaitReturn(stack, out returnAddress);
        }

        private bool TryPushZeroWaitReturn(uint stackPointer, uint value)
        {
            var address = unchecked(stackPointer - 4);
            if ((address & 3) != 0 || address > uint.MaxValue - 3 || _fastMemoryBus == null ||
                !_hasStablePhysicalMapping || !State.M68040Mmu.DirectIdentityAccessEnabled ||
                !_fastMemoryBus.TryGetJitZeroWaitWriteMemory(address, 4, out var memory, out var offset, out _) ||
                memory == null || offset < 0 || offset > memory.Length - 4 ||
                !IsM68040PhysicalAddressMapped(address, 4, M68kBusAccessKind.CpuDataWrite))
                return false;

            WriteDirectRamLong(memory, offset, value);
            _fastMemoryBus.CompleteJitZeroWaitWrite(address, 4);
            return true;
        }

        private bool TryPullZeroWaitReturn(uint address, out uint value)
        {
            value = 0;
            return (address & 3) == 0 && address <= uint.MaxValue - 3 && _fastMemoryBus != null &&
                _hasStablePhysicalMapping && State.M68040Mmu.DirectIdentityAccessEnabled &&
                IsM68040PhysicalAddressMapped(address, 4, M68kBusAccessKind.CpuDataRead) &&
                _fastMemoryBus.TryReadJitZeroWaitMemory(address, M68kOperandSize.Long, out value);
        }

        private bool TryPushM68000ZeroWaitReturn(uint stackPointer, uint value, uint codeStart, int byteLength)
        {
            var address = unchecked(stackPointer - 4);
            if ((address & 1) != 0 || address > 0x00FF_FFFCu ||
                (address < codeStart + (uint)byteLength && address + 4 > codeStart) ||
                _fastMemoryBus == null ||
                !_fastMemoryBus.TryGetJitZeroWaitWriteMemory(address, 4, out var memory, out var offset, out var kind) ||
                kind != M68kJitMemoryKind.FastRam || memory == null || offset < 0 || offset > memory.Length - 4)
            {
                return false;
            }

            // A 68000 BSR pushes the high word first.
            WriteDirectRamWord(memory, offset, (ushort)(value >> 16));
            WriteDirectRamWord(memory, offset + 2, (ushort)value);
            _fastMemoryBus.CompleteJitZeroWaitWrite(address, 4);
            return true;
        }

        private bool TryPullM68000ZeroWaitReturn(uint address, out uint value)
        {
            value = 0;
            return (address & 1) == 0 && address <= 0x00FF_FFFCu && _fastMemoryBus != null &&
                _fastMemoryBus.TryReadJitZeroWaitMemory(address, M68kOperandSize.Long, out value);
        }

        private void WriteLongDescending(uint address, uint value)
        {
            WriteWord(address + 2, (ushort)value);
            WriteWord(address, (ushort)(value >> 16));
        }

        private ushort PullWord()
        {
            var value = ReadWord(State.A[7]);
            State.SetActiveStackPointer(State.A[7] + 2);
            return value;
        }

        private uint PullLong()
        {
            var value = ReadLong(State.A[7]);
            State.SetActiveStackPointer(State.A[7] + 4);
            return value;
        }

        private void WriteDataRegister(int register, uint value, M68kOperandSize size)
        {
            var mask = M68kCpuState.Mask(size);
            State.D[register] = size == M68kOperandSize.Long
                ? value
                : (State.D[register] & ~mask) | (value & mask);
        }

        private void SetAddressRegister(int register, uint value)
        {
            if (register == 7)
            {
                State.SetActiveStackPointer(value);
                return;
            }

            State.A[register] = value;
        }

        private void SetCcr(ushort value)
        {
            State.StatusRegister = (ushort)((State.StatusRegister & 0xFFE0) | (value & 0x001F));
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

        private uint Subtract(uint destination, uint source, M68kOperandSize size, bool setExtend)
        {
            var arithmetic = M68kIntegerSemantics.Subtract(destination, source, size);
            State.SetNegativeZero(arithmetic.Value, size);
            State.SetFlag(M68kCpuState.Overflow, arithmetic.Overflow);
            State.SetFlag(M68kCpuState.Carry, arithmetic.Carry);
            if (setExtend)
            {
                State.SetFlag(M68kCpuState.Extend, arithmetic.Carry);
            }

            return arithmetic.Value;
        }

        private void SetBcdFlags(byte result, bool carry, bool overflow = false)
        {
            if (result != 0)
            {
                State.SetFlag(M68kCpuState.Zero, false);
            }

            State.SetFlag(M68kCpuState.Negative, (result & 0x80) != 0);
            State.SetFlag(M68kCpuState.Overflow, _cpuModel == M68kJitCpuModel.M68000 && overflow);
            State.SetFlag(M68kCpuState.Carry, carry);
            State.SetFlag(M68kCpuState.Extend, carry);
        }

        private uint ReadClassicCompiledMemoryValue(uint address, M68kOperandSize size)
        {
            if (_cpuModel != M68kJitCpuModel.M68000)
            {
                return ReadMemoryValue(address, size);
            }

            return size switch
            {
                M68kOperandSize.Byte => ReadClassicCompiledMemoryByte(address),
                M68kOperandSize.Word => ReadClassicCompiledMemoryWord(address),
                _ => ReadClassicCompiledMemoryLong(address)
            };
        }

        private uint ReadClassicCompiledMemoryByte(uint address)
        {
            if (_cpuModel != M68kJitCpuModel.M68000) return ReadByte(address);
            BeginClassicCompiledBusPhase(prefetchBeforeAccess: false, prefetchPhase: 0);
            address = Normalize(address);
            var cycle = _classicCompiledCpuBusCycle;
            var requestedCycle = cycle;
            var value = _bus.ReadByte(address, ref cycle, M68kBusAccessKind.CpuDataRead);
            if (_compiledM68000PipelineActive && _compiledM68000Microsequence.TimesByteRead)
            {
                var timing = _m68000BusCycleTiming?.GetM68000BusAccessTiming(
                    address,
                    M68kOperandSize.Byte,
                    M68kBusAccessKind.CpuDataRead,
                    isWrite: false,
                    requestedCycle,
                    cycle) ?? new M68000BusAccessTiming(cycle, cycle);
                _classicCompiledCpuBusCycle = timing.NextBusCycle;
                cycle = timing.ReadyCycle;
                if (State.Cycles < cycle)
                {
                    State.Cycles = cycle;
                }
                return value;
            }

            _classicCompiledCpuBusCycle = cycle;
            CompleteClassicCompiledBusPhase();
            return value;
        }

        private uint ReadClassicCompiledMemoryWord(uint address)
        {
            if (_cpuModel != M68kJitCpuModel.M68000) return ReadWord(address);
            BeginClassicCompiledBusPhase(prefetchBeforeAccess: false, prefetchPhase: 0);
            address = Normalize(address);
            if ((address & 1) != 0)
            {
                throw new M68kEmulationException($"Odd MC68000 compiled read at 0x{address:X8}.");
            }

            var cycle = _classicCompiledCpuBusCycle;
            var requestedCycle = cycle;
            var value = _bus.ReadWord(address, ref cycle, M68kBusAccessKind.CpuDataRead);
            if (_compiledM68000PipelineActive && _compiledM68000Microsequence.TimesWordRead)
            {
                var timing = _m68000BusCycleTiming?.GetM68000BusAccessTiming(
                    address,
                    M68kOperandSize.Word,
                    M68kBusAccessKind.CpuDataRead,
                    isWrite: false,
                    requestedCycle,
                    cycle) ?? new M68000BusAccessTiming(cycle, cycle);
                _classicCompiledCpuBusCycle = timing.NextBusCycle;
                cycle = timing.ReadyCycle;
                if (State.Cycles < cycle)
                {
                    State.Cycles = cycle;
                }
                return value;
            }
            else
            {
                _classicCompiledCpuBusCycle = cycle;
            }
            CompleteClassicCompiledBusPhase();
            return value;
        }

        private uint ReadClassicCompiledMemoryLong(uint address)
        {
            if (_cpuModel != M68kJitCpuModel.M68000) return ReadLong(address);
            BeginClassicCompiledBusPhase(prefetchBeforeAccess: false, prefetchPhase: 0);
            address = Normalize(address);
            if ((address & 1) != 0)
            {
                throw new M68kEmulationException($"Odd MC68000 compiled read at 0x{address:X8}.");
            }

            var cycle = _classicCompiledCpuBusCycle;
            var value = _bus.ReadLong(address, ref cycle, M68kBusAccessKind.CpuDataRead);
            _classicCompiledCpuBusCycle = cycle;
            CompleteClassicCompiledBusPhase();
            return value;
        }

        private void WriteClassicCompiledMemoryValue(uint address, uint value, M68kOperandSize size)
        {
            if (_cpuModel != M68kJitCpuModel.M68000)
            {
                WriteMemoryValue(address, value, size);
                return;
            }

            switch (size)
            {
                case M68kOperandSize.Byte:
                    WriteClassicCompiledMemoryByte(address, value);
                    return;
                case M68kOperandSize.Word:
                    WriteClassicCompiledMemoryWord(address, value);
                    return;
                default:
                    WriteClassicCompiledMemoryLong(address, value);
                    return;
            }
        }

        private void WriteClassicCompiledMemoryByte(uint address, uint value)
        {
            if (_cpuModel != M68kJitCpuModel.M68000) { WriteByte(address, (byte)value); return; }
            BeginClassicCompiledBusPhase(prefetchBeforeAccess: true, prefetchPhase: 4);
            address = Normalize(address);
            var cycle = _classicCompiledCpuBusCycle;
            var requestedCycle = cycle;
            _bus.WriteByte(address, (byte)value, ref cycle, M68kBusAccessKind.CpuDataWrite);
            if (_compiledM68000PipelineActive && _compiledM68000Microsequence.TimesByteWrite)
            {
                var timing = _m68000BusCycleTiming?.GetM68000BusAccessTiming(
                    address,
                    M68kOperandSize.Byte,
                    M68kBusAccessKind.CpuDataWrite,
                    isWrite: true,
                    requestedCycle,
                    cycle) ?? new M68000BusAccessTiming(cycle, cycle);
                _classicCompiledCpuBusCycle = timing.NextBusCycle;
                cycle = timing.ReadyCycle;
                if (State.Cycles < cycle)
                {
                    State.Cycles = cycle;
                }
                return;
            }

            _classicCompiledCpuBusCycle = cycle;
            CompleteClassicCompiledBusPhase();
        }

        private void WriteClassicCompiledMemoryWord(uint address, uint value)
        {
            if (_cpuModel != M68kJitCpuModel.M68000) { WriteWord(address, (ushort)value); return; }
            BeginClassicCompiledBusPhase(prefetchBeforeAccess: true, prefetchPhase: 4);
            address = Normalize(address);
            if ((address & 1) != 0)
            {
                throw new M68kEmulationException($"Odd MC68000 compiled write at 0x{address:X8}.");
            }

            var cycle = _classicCompiledCpuBusCycle;
            var requestedCycle = cycle;
            _bus.WriteWord(address, (ushort)value, ref cycle, M68kBusAccessKind.CpuDataWrite);
            if (_compiledM68000PipelineActive && _compiledM68000Microsequence.TimesWordWrite)
            {
                var timing = _m68000BusCycleTiming?.GetM68000BusAccessTiming(
                    address,
                    M68kOperandSize.Word,
                    M68kBusAccessKind.CpuDataWrite,
                    isWrite: true,
                    requestedCycle,
                    cycle) ?? new M68000BusAccessTiming(cycle, cycle);
                _classicCompiledCpuBusCycle = timing.NextBusCycle;
                cycle = timing.ReadyCycle;
                if (State.Cycles < cycle)
                {
                    State.Cycles = cycle;
                }
                return;
            }
            else
            {
                _classicCompiledCpuBusCycle = cycle;
            }
            CompleteClassicCompiledBusPhase();
        }

        private void WriteClassicCompiledMemoryLong(uint address, uint value)
        {
            if (_cpuModel != M68kJitCpuModel.M68000) { WriteLong(address, value); return; }
            BeginClassicCompiledBusPhase(prefetchBeforeAccess: true, prefetchPhase: 4);
            address = Normalize(address);
            if ((address & 1) != 0)
            {
                throw new M68kEmulationException($"Odd MC68000 compiled write at 0x{address:X8}.");
            }

            var cycle = _classicCompiledCpuBusCycle;
            _bus.WriteLong(address, value, ref cycle, M68kBusAccessKind.CpuDataWrite);
            _classicCompiledCpuBusCycle = cycle;
            CompleteClassicCompiledBusPhase();
        }

        private void BeginClassicCompiledBusPhase(bool prefetchBeforeAccess, int prefetchPhase)
        {
            if (!_classicCompiledTimingActive || _minimalCycleTiming)
            {
                return;
            }

            if (prefetchBeforeAccess && !_classicCompiledPrefetchHandled)
            {
                _classicCompiledCpuBusCycle = _compiledInstructionPreviousCycle + prefetchPhase;
                _classicCompiledPrefetchHandled = true;
            }
            else
            {
                _classicCompiledCpuBusCycle = Math.Max(
                    _classicCompiledCpuBusCycle,
                    _compiledInstructionPreviousCycle);
            }

        }

        private void CompleteClassicCompiledBusPhase()
        {
            if (_classicCompiledTimingActive && !_minimalCycleTiming)
            {
                if (State.Cycles < _classicCompiledCpuBusCycle)
                {
                    State.Cycles = _classicCompiledCpuBusCycle;
                }
            }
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

        private void SetLogicFlags(uint value, M68kOperandSize size)
        {
            State.SetNegativeZero(value, size);
            State.SetFlag(M68kCpuState.Overflow, false);
            State.SetFlag(M68kCpuState.Carry, false);
        }

        private bool CheckCondition(int condition)
            => M68kIntegerSemantics.EvaluateCondition(State.StatusRegister, condition);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddCycles(int cycles)
        {
            Debug.Assert(cycles > 0, "MC68000 cycle increments must be positive.");
            cycles = GetEffectiveCompiledCycles(cycles);
            if (_compiledInstructionCycleFloorActive)
            {
                CompleteCompiledInstructionCycles(cycles);
                return;
            }

            State.Cycles += cycles;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CompleteCompiledInstructionCycles(int cycles)
        {
            Debug.Assert(cycles > 0, "MC68000 cycle increments must be positive.");
            cycles = GetEffectiveCompiledCycles(cycles);
            var floor = _compiledInstructionPreviousCycle + cycles;
            if (_classicCompiledTimingActive && !_minimalCycleTiming)
            {
                if (!_classicCompiledPrefetchHandled)
                {
                    _classicCompiledCpuBusCycle = Math.Max(
                        _classicCompiledCpuBusCycle,
                        _compiledInstructionPreviousCycle + 4);
                }

                floor = Math.Max(floor, _classicCompiledCpuBusCycle);
            }

            if (State.Cycles < floor)
            {
                State.Cycles = floor;
            }

            _compiledInstructionCycleFloorActive = false;
            _classicCompiledTimingActive = false;
            _classicCompiledPrefetchHandled = false;
        }

        private int GetEffectiveCompiledCycles(int cycles)
            => _minimalCycleTiming ? 1 : cycles;

        private void RaiseException(int vector, uint stackedProgramCounter, int cycles)
        {
            if (_cpuModel == M68kJitCpuModel.M68040)
            {
                RaiseM68040Format0Exception(vector, stackedProgramCounter, cycles);
                return;
            }

            var savedStatusRegister = State.StatusRegister;
            State.RecordException(vector, stackedProgramCounter, savedStatusRegister);
            State.StatusRegister |= M68kCpuState.Supervisor;
            PushLong(stackedProgramCounter);
            PushWord(savedStatusRegister);
            State.ProgramCounter = ReadLong((uint)(vector * 4));
            AddCycles(cycles);
        }

        private static uint AddressIncrement(int register, M68kOperandSize size)
            => M68kIntegerSemantics.AddressIncrement(register, size);

        private static int CountBits(int value)
            => M68kIntegerSemantics.CountBits((uint)value);

        private void AddTrace(TraceEntry trace)
        {
            RemoveTrace(trace.Root);
            RemoveV2HandoffCacheEntries(trace.Root);
            _traces[trace.Root] = trace;
            ForEachTracePage(trace, page =>
            {
                if (!_traceRootsByPage.TryGetValue(page, out var roots))
                {
                    roots = new HashSet<uint>();
                    _traceRootsByPage[page] = roots;
                }

                roots.Add(trace.Root);
            });
        }

        private bool RemoveTrace(uint root)
        {
            root = Normalize(root);
            if (!_traces.TryGetValue(root, out var trace))
            {
                return false;
            }

            _traces.Remove(root);
            if (ReferenceEquals(_fastRamFusionContinuation, trace))
                _fastRamFusionContinuation = null;
            _v2TraceHits.Remove(root);
            _v2TraceBranchExits.Remove(root);
            _v2UnsupportedGraphHoleExits.Remove(root);
            _v2ZeroInstructionExits.Remove(root);
            _v2BlockedPromotionTiers.Remove(root);
            _fastRamFusionCandidates?.Remove(root);
            _v2HandoffQueuePressures.Remove(root);
            _v2BranchPressureLimitedRoots.Remove(root);
            _v2BranchPressureQueuedTargets.Remove(root);
            _v2DisabledRoots.Remove(root);
            _v2DisabledRootReasons.Remove(root);
            RemoveV2HandoffCacheEntries(root);
            RemoveV2HandoffBlockCacheEntries(root);
            RemoveV2BranchPressureTargetEntries(root);
            ForEachTracePage(trace, page =>
            {
                if (!_traceRootsByPage.TryGetValue(page, out var roots))
                {
                    return;
                }

                roots.Remove(root);
                if (roots.Count == 0)
                {
                    _traceRootsByPage.Remove(page);
                }
            });
            return true;
        }

        private void RemoveV2HandoffCacheEntries(uint root)
        {
            if (_v2HandoffTraceCache.Count == 0)
            {
                return;
            }

            root = Normalize(root);
            List<ulong>? keysToRemove = null;
            foreach (var key in _v2HandoffTraceCache)
            {
                DecodeV2HandoffCacheKey(key, out var source, out var target);
                if (source != root && target != root)
                {
                    continue;
                }

                keysToRemove ??= new List<ulong>();
                keysToRemove.Add(key);
            }

            if (keysToRemove == null)
            {
                return;
            }

            foreach (var key in keysToRemove)
            {
                _v2HandoffTraceCache.Remove(key);
            }
        }

        private void RemoveV2HandoffBlockCacheEntries(uint root)
        {
            if (_v2HandoffBlockCache.Count == 0)
            {
                return;
            }

            root = Normalize(root);
            List<ulong>? keysToRemove = null;
            foreach (var key in _v2HandoffBlockCache.Keys)
            {
                DecodeV2HandoffCacheKey(key, out var source, out var target);
                if (source != root && target != root)
                {
                    continue;
                }

                keysToRemove ??= new List<ulong>();
                keysToRemove.Add(key);
            }

            if (keysToRemove == null)
            {
                return;
            }

            foreach (var key in keysToRemove)
            {
                _v2HandoffBlockCache.Remove(key);
            }
        }

        private void RemoveV2BranchPressureTargetEntries(uint root)
        {
            if (_v2BranchPressureLimitedTargets.Count == 0)
            {
                return;
            }

            root = Normalize(root);
            List<ulong>? keysToRemove = null;
            foreach (var key in _v2BranchPressureLimitedTargets)
            {
                DecodeV2HandoffCacheKey(key, out var source, out var target);
                if (source != root && target != root)
                {
                    continue;
                }

                keysToRemove ??= new List<ulong>();
                keysToRemove.Add(key);
            }

            if (keysToRemove == null)
            {
                return;
            }

            foreach (var key in keysToRemove)
            {
                _v2BranchPressureLimitedTargets.Remove(key);
            }
        }

        private static void ForEachTracePage(TraceEntry trace, Action<uint> action)
        {
            var remaining = trace.ByteLength;
            var current = trace.CodeStart;
            while (remaining > 0)
            {
                action(GetCodePageKey(current));
                var step = Math.Min(remaining, CodeGenerationPageSize - ((int)current & (CodeGenerationPageSize - 1)));
                remaining -= step;
                current = Normalize(current + (uint)step);
            }
        }

        private static uint GetCodePageKey(uint address)
            => Normalize(address) & ~(uint)(CodeGenerationPageSize - 1);

        private static bool RangesOverlap(uint leftAddress, int leftByteCount, uint rightAddress, int rightByteCount)
        {
            if (leftByteCount <= 0 || rightByteCount <= 0)
            {
                return false;
            }

            var leftStart = Normalize(leftAddress);
            var rightStart = Normalize(rightAddress);
            var leftEnd = (ulong)leftStart + (uint)leftByteCount;
            var rightEnd = (ulong)rightStart + (uint)rightByteCount;
            return (ulong)leftStart < rightEnd && (ulong)rightStart < leftEnd;
        }

        private void ClearRuntimeState()
        {
            _fastRamFusionCandidates?.Clear();
            _fastRamLoopEntryProbes?.Clear();
            _fastRamLoopEntries?.Clear();
            _fastRamLoops?.Clear();
            _fastRamResume = null;
            ResetExecutionTransientState();
            _traces.Clear();
            _traceRootsByPage.Clear();
            _hotCounters.Clear();
            _blacklist.Clear();
            _v2TraceHits.Clear();
            _v2TraceBranchExits.Clear();
            _v2UnsupportedGraphHoleExits.Clear();
            _v2ZeroInstructionExits.Clear();
            _v2BlockedPromotionTiers.Clear();
            _v2HandoffQueuePressures.Clear();
            _v2BranchPressureLimitedRoots.Clear();
            _v2BranchPressureLimitedTargets.Clear();
            _v2BranchPressureQueuedTargets.Clear();
            _v2DisabledRoots.Clear();
            _v2DisabledRootReasons.Clear();
            _v2HandoffTraceCache.Clear();
            _v2HandoffBlockCache.Clear();
            _fallbackReasonCauses.Clear();
            _fallbackInstructionCauses.Clear();
            _fallbackRootCauses.Clear();
            _fallbackInstructionCauseCache.Clear();
            unchecked
            {
                _asyncCompileEpoch++;
            }

            _asyncCompiler?.Clear();
        }

        private void ResetExecutionStateBookkeeping()
        {
            _fallbackFetchSynchronized = true;
            _fallbackExpectedProgramCounter = State.ProgramCounter;
            _classicCompiledCpuBusCycle = State.Cycles;
            _classicCompiledBusSynchronized = false;
            _classicCompiledTimingActive = false;
            _classicCompiledPrefetchHandled = false;
            _compiledInstructionPreviousCycle = State.Cycles;
            _compiledInstructionCycleFloorActive = false;
            ResetExecutionTransientState();
        }

        private void ResetExecutionTransientState()
        {
            _fastRamFusionContinuation = null;
            _compiledM68040FpuExceptionPending = false;
            _directPseudoFastAccessCount = 0;
            _directPseudoFastLongAccessBits = 0;
            _directRamWritePending = false;
            _directRamWriteStart = 0;
            _directRamWriteEnd = 0;
            _pendingFallbackReason = M68kJitFallbackReason.Unknown;
            ClearPendingV2OutOfBlockBranch();
        }

        private bool TryQueueAsyncTraceCompilation(
            uint root,
            V2TraceTier tier,
            M68kJitCompileReason reason,
            int priority,
            bool branchPressurePromotion)
            => TryQueueAsyncTraceCompilation(
                root,
                tier,
                reason,
                priority,
                branchPressurePromotion,
                out _);

        private bool TryQueueAsyncTraceCompilation(
            uint root,
            V2TraceTier tier,
            M68kJitCompileReason reason,
            int priority,
            bool branchPressurePromotion,
            out M68kAsyncJitQueueResult queueResult)
        {
            queueResult = M68kAsyncJitQueueResult.Dropped;
            if (_asyncCompiler == null || !CanUseJitForCurrentCacheState())
            {
                return false;
            }

            priority = CalculateAsyncCompilePriority(
                root,
                tier,
                reason,
                priority,
                branchExits: 0,
                hasInternalLoop: false);
            var key = new M68kJitCompileKey(root, tier, M68kJitCompileKind.Trace);
            if (TryResolveAsyncRequest(key, priority, root, out queueResult))
                return true;

            if (_amigaBus == null ||
                !_amigaBus.TryCaptureJitCodeSnapshot(root, GetAsyncSnapshotByteCount(tier), out var snapshot))
            {
                return false;
            }

            var input = new M68kTraceCompilationInput(
                root,
                tier,
                reason,
                snapshot,
                CreateTraceCompilationOptions(root, reason));
            var request = M68kJitCompileRequest.ForTrace(
                _asyncCompileEpoch,
                priority,
                branchPressurePromotion,
                input);
            queueResult = _asyncCompiler.Enqueue(request, out var queueDepth);
            RecordAsyncQueueResult(queueResult);
            _counters.AsyncMaxQueueDepth = Math.Max(_counters.AsyncMaxQueueDepth, queueDepth);
            return true;
        }

        private bool TryQueueAsyncV2Promotion(
            TraceEntry trace,
            V2TraceTier tier,
            bool branchPressurePromotion,
            int priority)
        {
            if (_asyncCompiler == null)
            {
                return false;
            }

            var key = new M68kJitCompileKey(trace.Root, tier, M68kJitCompileKind.Promotion);
            if (TryResolveAsyncRequest(key, priority, trace.CodeStart, out _))
                return true;

            if (_amigaBus == null ||
                !_amigaBus.TryCaptureJitCodeSnapshot(trace.CodeStart, GetAsyncSnapshotByteCount(tier), out var snapshot))
            {
                return false;
            }

            var input = new M68kV2PromotionCompilationInput(
                trace.Root,
                tier,
                trace.CodeStart,
                trace.ByteLength,
                snapshot,
                CreateTraceCompilationOptions(trace.Root, M68kJitCompileReason.Promotion));
            var request = M68kJitCompileRequest.ForPromotion(
                _asyncCompileEpoch,
                priority,
                branchPressurePromotion,
                input);
            RecordAsyncQueueResult(_asyncCompiler.Enqueue(request, out var queueDepth));
            _counters.AsyncMaxQueueDepth = Math.Max(_counters.AsyncMaxQueueDepth, queueDepth);
            return true;
        }

        private bool TryResolveAsyncRequest(
            M68kJitCompileKey key, int priority, uint codeStart, out M68kAsyncJitQueueResult result)
        {
            if (!_asyncCompiler!.TryResolveWithoutSnapshot(key, priority, out result, out var queueDepth))
                return false;

            // A failed capture follows the caller's synchronous fallback policy.
            // Only skip that capture for a rejected request if it would succeed.
            if (result == M68kAsyncJitQueueResult.Dropped)
            {
                if (_amigaBus?.CanCaptureJitCodeSnapshot(codeStart, GetAsyncSnapshotByteCount(key.Tier)) != true)
                    return false;
            }
            else
            {
                _counters.AsyncPriorityBumps++;
            }

            RecordAsyncQueueResult(result);
            _counters.AsyncSnapshotCapturesAvoided++;
            _counters.AsyncMaxQueueDepth = Math.Max(_counters.AsyncMaxQueueDepth, queueDepth);
            return true;
        }

        private M68kTraceCompilationOptions CreateTraceCompilationOptions(uint root, M68kJitCompileReason reason)
        {
            var workerGraphExpansionEnabled = reason is not (
                M68kJitCompileReason.Handoff or
                M68kJitCompileReason.GraphHole or
                M68kJitCompileReason.BranchPressure);
            return CreateTraceCompilationOptions(root, workerGraphExpansionEnabled);
        }

        private M68kTraceCompilationOptions CreateTraceCompilationOptions(uint root, bool workerGraphExpansionEnabled)
            => new M68kTraceCompilationOptions(
                _v2Enabled && !_v2DisabledRoots.Contains(root),
                _v2Tier3Enabled,
                _v2MemoryReadEnabled,
                _v2BusAccessEnabled,
                _v2FastReadEnabled,
                _v2BusGraphEnabled || _v2BusAccessEnabled,
                workerGraphExpansionEnabled,
                _cpuModel == M68kJitCpuModel.M68040 && State.M68040Mmu.Enabled,
                _cpuModel == M68kJitCpuModel.M68040 && _directRamBus != null && _directRamMap.IsValid,
                _uncachedFastRamTraces,
                _minimalCycleTiming,
                _cpuModel,
                GetCurrentM68040MmuGeneration());

        private int CalculateAsyncCompilePriority(
            uint root,
            V2TraceTier tier,
            M68kJitCompileReason reason,
            int hits,
            int branchExits,
            bool hasInternalLoop)
        {
            var tierBonus = tier switch
            {
                V2TraceTier.Tier3 => 65_536,
                V2TraceTier.Tier2 => 16_384,
                V2TraceTier.Tier1 => 4_096,
                _ => 0
            };
            var reasonBonus = reason switch
            {
                M68kJitCompileReason.Handoff => 8_192,
                M68kJitCompileReason.BranchPressure => 4_096,
                M68kJitCompileReason.Promotion => 2_048,
                M68kJitCompileReason.GraphHole => 1_024,
                _ => 0
            };
            var loopBonus = hasInternalLoop ? 512 : 0;
            var blacklistPenalty = _blacklist.ContainsKey(root) ? 4_096 : 0;
            return Math.Max(0, hits + (branchExits * 4) + tierBonus + reasonBonus + loopBonus - blacklistPenalty);
        }

        private static int GetAsyncSnapshotByteCount(V2TraceTier tier)
        {
            var snapshotTier = tier switch
            {
                V2TraceTier.Tier0 or V2TraceTier.None => V2TraceTier.Tier1,
                V2TraceTier.Tier1 => V2TraceTier.Tier2,
                V2TraceTier.Tier2 => V2TraceTier.Tier3,
                _ => tier
            };
            var (_, tierBytes) = GetV2TierLimits(snapshotTier);
            return Math.Max(MaxTraceBytes, tierBytes);
        }

        private void RecordAsyncQueueResult(M68kAsyncJitQueueResult result)
        {
            switch (result)
            {
                case M68kAsyncJitQueueResult.Queued:
                    _counters.AsyncRequestsQueued++;
                    break;
                case M68kAsyncJitQueueResult.DedupedPending:
                case M68kAsyncJitQueueResult.DedupedCompiling:
                    _counters.AsyncRequestsDeduped++;
                    break;
                case M68kAsyncJitQueueResult.Dropped:
                    _counters.AsyncRequestsDropped++;
                    break;
            }
        }

        private void DrainAsyncCompileResults()
        {
            if (_asyncCompiler == null)
            {
                return;
            }

            while (_asyncCompiler.TryDequeueCompleted(out var result))
            {
                _counters.AsyncWorkerCompilesStarted++;
                _counters.AsyncWorkerCompileMilliseconds += Math.Max(0, result.CompileMilliseconds);
                _counters.AsyncWorkerCompileAllocatedBytes += Math.Max(0, result.CompileAllocatedBytes);
                if (!result.Succeeded)
                {
                    _counters.AsyncWorkerCompilesFailed++;
                    RecordAsyncCompileFailure(result);
                    continue;
                }

                _counters.AsyncWorkerCompilesCompleted++;
                if (result.Epoch != _asyncCompileEpoch)
                {
                    _counters.AsyncCompletedDiscardedSuperseded++;
                    continue;
                }

                if (result.Trace.HasValue)
                {
                    InstallAsyncTraceResult(result);
                }
                else if (result.Promotion.HasValue)
                {
                    InstallAsyncPromotionResult(result);
                }
            }
        }

        private void RecordAsyncCompileFailure(M68kJitCompileResult result)
        {
            if (result.Key.Kind == M68kJitCompileKind.FastRamFusion)
                return;

            if (result.Key.Kind == M68kJitCompileKind.Promotion)
            {
                BlockV2PromotionTier(result.Key.Root, result.Key.Tier);
                return;
            }

            if (result.Reason == M68kJitCompileReason.Handoff)
            {
                _v2HandoffQueuePressures.Remove(result.Key.Root);
                RecordV2TraceHandoffBlock("no-trace-compile-failed", result.Key.Root, countFailure: false);
            }
            else if (result.Reason == M68kJitCompileReason.BranchPressure)
            {
                _v2BranchPressureQueuedTargets.Remove(result.Key.Root);
            }

            _blacklist[result.Key.Root] = BlacklistHits;
            _counters.BlacklistCount++;
        }

        private void InstallAsyncTraceResult(M68kJitCompileResult result)
        {
            var plan = result.Trace!.Value.Plan;
            if (!CanUseJitForCurrentCacheState())
            {
                _counters.AsyncCompletedDiscardedSuperseded++;
                if (plan.Reason == M68kJitCompileReason.Handoff)
                {
                    _v2HandoffQueuePressures.Remove(plan.Root);
                    RecordV2TraceHandoffBlock("no-trace-cache-disabled", plan.Root, countFailure: false);
                }
                else if (plan.Reason == M68kJitCompileReason.BranchPressure)
                {
                    _v2BranchPressureQueuedTargets.Remove(plan.Root);
                }

                return;
            }

            if (plan.Reason == M68kJitCompileReason.Handoff)
            {
                _v2HandoffQueuePressures.Remove(plan.Root);
            }

            if (plan.Reason == M68kJitCompileReason.BranchPressure)
            {
                _v2BranchPressureQueuedTargets.Remove(plan.Root);
            }

            if (_traces.TryGetValue(plan.Root, out var existing) &&
                !AsyncTraceResultImprovesExistingTrace(existing, result.Trace.Value.Trace))
            {
                _counters.AsyncCompletedDiscardedSuperseded++;
                if (plan.Reason == M68kJitCompileReason.Handoff)
                {
                    RecordV2TraceHandoffBlock("no-trace-superseded", plan.Root, countFailure: false);
                }

                return;
            }

            if (!TracePlanGenerationMatches(plan.CodeStart, plan.ByteLength, plan.StartGeneration, plan.EndGeneration, plan.CodeWords))
            {
                _counters.AsyncCompletedDiscardedStale++;
                if (plan.Reason == M68kJitCompileReason.Handoff)
                {
                    RecordV2TraceHandoffBlock("no-trace-stale", plan.Root, countFailure: false);
                }

                return;
            }

            if (plan.M68040MmuGeneration != GetCurrentM68040MmuGeneration())
            {
                _counters.AsyncCompletedDiscardedStale++;
                return;
            }

            AddTrace(result.Trace.Value.Trace);
            _counters.AsyncCompletedInstalled++;
            _counters.CompiledTraces++;
            RecordTracePlanCompiledCounters(plan);
            RecordAsyncTierInstall(plan.V2Trace.Tier);
            if (plan.Reason == M68kJitCompileReason.GraphHole)
            {
                _counters.V2GraphHoleTargetCompiles++;
            }
            else if (plan.Reason == M68kJitCompileReason.Handoff)
            {
                RecordV2TraceHandoffBlock("no-trace-installed", plan.Root, countFailure: false);
            }
        }

        private static bool AsyncTraceResultImprovesExistingTrace(TraceEntry existing, TraceEntry candidate)
        {
            if (existing.HasFastRamFusionEntries)
                return false;

            if (candidate.V2Compiled == null)
            {
                return false;
            }

            if (existing.V2Compiled == null)
            {
                return true;
            }

            if (candidate.V2Tier > existing.V2Tier)
            {
                return true;
            }

            return candidate.V2Tier == existing.V2Tier &&
                candidate.V2InstructionCount > existing.V2InstructionCount;
        }

        private void InstallAsyncPromotionResult(M68kJitCompileResult result)
        {
            var promotion = result.Promotion!.Value;
            var plan = promotion.Plan;
            if (!CanUseJitForCurrentCacheState())
            {
                _counters.AsyncCompletedDiscardedSuperseded++;
                return;
            }

            var fastRamFusion = result.Key.Kind == M68kJitCompileKind.FastRamFusion;
            if (!_traces.TryGetValue(plan.Root, out var current) ||
                current.V2Compiled == null || current.HasFastRamFusionEntries ||
                (fastRamFusion
                    ? !CanInstallFastRamFusion(current, plan)
                    : current.V2Tier >= plan.Tier))
            {
                _counters.AsyncCompletedDiscardedSuperseded++;
                return;
            }

            if (!TracePlanGenerationMatches(plan.CodeStart, plan.ByteLength, plan.StartGeneration, plan.EndGeneration, plan.CodeWords))
            {
                _counters.AsyncCompletedDiscardedStale++;
                return;
            }

            if (plan.M68040MmuGeneration != GetCurrentM68040MmuGeneration())
            {
                _counters.AsyncCompletedDiscardedStale++;
                return;
            }

            if (!V2PromotionExpandsTrace(current, promotion.Compiled) &&
                (!result.BranchPressurePromotion || !CanV2TierPromoteFurther(plan.Tier)))
            {
                BlockV2PromotionTier(plan.Root, plan.Tier);
                _counters.AsyncCompletedDiscardedSuperseded++;
                return;
            }

            var updated = current.WithV2(
                plan.CodeStart,
                plan.ByteLength,
                plan.StartGeneration,
                plan.EndGeneration,
                plan.CodeWords,
                promotion.Compiled.Compiled!,
                promotion.Compiled.Tier,
                promotion.Compiled.InstructionCount,
                promotion.Compiled.HasInternalLoop,
                promotion.Compiled.PureCpuBatchEligible,
                _cpuModel == M68kJitCpuModel.M68000
                    ? GetM68000V2PipelineMode(
                        promotion.Compiled.Instructions,
                        promotion.Compiled.PureCpuBatchEligible,
                        promotion.Compiled.HasInternalLoop)
                    : M68000V2PipelineMode.Discard,
                hasFastRamFusionEntries: fastRamFusion);
            AddTrace(updated);
            _counters.AsyncCompletedInstalled++;
            _v2TraceBranchExits[plan.Root] = 0;
            _v2BlockedPromotionTiers.Remove(plan.Root);
            RecordV2CompiledTrace(plan.Tier);
            RecordAsyncTierInstall(plan.Tier);
            if (plan.V2Trace.WorkerGraphExpanded)
            {
                _counters.V2WorkerExpandedGraphs++;
                _counters.V2WorkerExpandedGraphInstructions += plan.V2Trace.InstructionCount;
                _counters.V2WorkerExpandedGraphBytes += plan.V2Trace.ByteLength;
            }

            _counters.V2TierPromotions++;
            if (result.BranchPressurePromotion)
            {
                _counters.V2TierPressurePromotions++;
            }
        }

        private bool TracePlanGenerationMatches(
            uint codeStart,
            int byteLength,
            uint startGeneration,
            uint endGeneration,
            ushort[] codeWords)
        {
            if (_amigaBus == null ||
                !_amigaBus.CodeRangeGenerationMatches(codeStart, byteLength, startGeneration, endGeneration))
            {
                return false;
            }

            var address = codeStart;
            for (var i = 0; i < codeWords.Length; i++)
            {
                if (_amigaBus.ReadHostWord(address) != codeWords[i])
                {
                    return false;
                }

                address = Normalize(address + 2);
            }

            return true;
        }

        private void RecordAsyncTierInstall(V2TraceTier tier)
        {
            switch (tier)
            {
                case V2TraceTier.Tier3:
                    _counters.AsyncTier3Installs++;
                    break;
                case V2TraceTier.Tier2:
                    _counters.AsyncTier2Installs++;
                    break;
                case V2TraceTier.Tier1:
                    _counters.AsyncTier1Installs++;
                    break;
                default:
                    _counters.AsyncTier0Installs++;
                    break;
            }
        }

        private void ClearPendingV2OutOfBlockBranch()
            => _v2PendingOutOfBlockBranch = false;

        private bool CanUseJitForCurrentCacheState()
            => CanUseJitForCacheState(Normalize(State.ProgramCounter));

        private bool CanUseJitForCacheState(uint root)
            => CanUseJitForCacheState(root, out _);

        private bool CanUseJitForCacheState(uint root, out bool addressEligibilityChecked)
        {
            addressEligibilityChecked = false;
            if (_cpuModel != M68kJitCpuModel.M68040)
            {
                return true;
            }

            if (_amigaBus == null ||
                !TryProbeInstructionAddress(root, out var physical))
            {
                return false;
            }

            if (InstructionCacheEnabled ||
                (_uncachedFastRamTraces && State.M68040Mmu.DirectIdentityAccessEnabled && IsUncachedFastCode(root)))
            {
                // The dispatch eligibility check would query this same physical word.
                addressEligibilityChecked = true;
                return _amigaBus.IsJitCodeAddress(
                    physical,
                    byteCount: 2,
                    M68kBusAccessKind.CpuInstructionFetch);
            }

            return _amigaBus.IsJitReadOnlyCodeAddress(
                physical,
                byteCount: 2,
                M68kBusAccessKind.CpuInstructionFetch);
        }

        private static uint Normalize(uint address)
            => address >= 0x1000_0000u ? address : address & 0x00FF_FFFFu;

        private static uint GetBranchTarget(M68kDecodedInstruction instruction)
            => Normalize(instruction.BranchBase + unchecked((uint)instruction.Displacement));

        private static uint GetInstructionFallthrough(M68kDecodedInstruction instruction)
            => Normalize(instruction.ProgramCounter + (uint)instruction.Length);

        internal static int EstimateMoveCycles(M68kDecodedEa source, M68kDecodedEa destination, M68kOperandSize size)
        {
            if (destination.Kind is M68kJitEaKind.DataRegister or M68kJitEaKind.AddressRegister)
            {
                return 4 + GetEaOperandCyclesForTiming(source, size);
            }

            var baseCycles = size == M68kOperandSize.Long ? 8 : 4;
            return baseCycles + GetEaOperandCyclesForTiming(source, size) + GetMoveDestinationEaCyclesForTiming(destination);
        }

        private uint GetCurrentM68040MmuGeneration()
            => _cpuModel == M68kJitCpuModel.M68040 ? State.M68040Mmu.Generation : 0;

        internal static int GetEaOperandCyclesForTiming(M68kDecodedEa ea, M68kOperandSize size)
        {
            return size == M68kOperandSize.Long
                ? GetLongEaOperandCycles(ea)
                : GetByteWordEaOperandCycles(ea);
        }

        private static int GetMoveDestinationEaCyclesForTiming(M68kDecodedEa destination)
        {
            return destination.Kind switch
            {
                M68kJitEaKind.AddressIndirect or
                M68kJitEaKind.AddressPostincrement or
                M68kJitEaKind.AddressPredecrement => 4,
                M68kJitEaKind.AddressDisplacement or
                M68kJitEaKind.AbsoluteWord => 8,
                M68kJitEaKind.AddressIndex => 10,
                M68kJitEaKind.AbsoluteLong => 12,
                _ => 0
            };
        }

        private static int GetPeaCyclesForTiming(M68kDecodedEa source)
        {
            return source.Kind switch
            {
                M68kJitEaKind.AddressIndirect => 12,
                M68kJitEaKind.AddressDisplacement or
                M68kJitEaKind.AbsoluteWord or
                M68kJitEaKind.PcDisplacement => 16,
                M68kJitEaKind.AddressIndex or
                M68kJitEaKind.AbsoluteLong or
                M68kJitEaKind.PcIndex => 20,
                _ => 12
            };
        }

        internal static int GetLeaCyclesForTiming(M68kDecodedEa source)
            => source.Kind switch
            {
                M68kJitEaKind.AddressIndirect => 4,
                M68kJitEaKind.AddressDisplacement or
                M68kJitEaKind.AbsoluteWord or
                M68kJitEaKind.PcDisplacement => 8,
                M68kJitEaKind.AddressIndex or
                M68kJitEaKind.AbsoluteLong or
                M68kJitEaKind.PcIndex => 12,
                _ => throw new InvalidOperationException("Invalid LEA effective-address timing kind.")
            };

        internal static int GetJmpCyclesForTiming(M68kDecodedEa source)
            => source.Kind switch
            {
                M68kJitEaKind.AddressIndirect => 8,
                M68kJitEaKind.AddressDisplacement or
                M68kJitEaKind.AbsoluteWord or
                M68kJitEaKind.PcDisplacement => 10,
                M68kJitEaKind.AbsoluteLong => 12,
                M68kJitEaKind.AddressIndex or
                M68kJitEaKind.PcIndex => 14,
                _ => throw new InvalidOperationException("Invalid JMP effective-address timing kind.")
            };

        internal static int GetJsrCyclesForTiming(M68kDecodedEa source)
            => source.Kind == M68kJitEaKind.AddressIndirect
                ? 16
                : GetJmpCyclesForTiming(source) + 8;

        internal static int GetMultiplyCycles(int sourceEaCycles, uint sourceValue, bool signed)
            => M68kIntegerSemantics.GetMultiplyCycles(sourceEaCycles, sourceValue, signed);

        internal static int GetUnaryCyclesForTiming(
            M68kJitOperation operation,
            M68kDecodedEa ea,
            M68kOperandSize size)
        {
            if (ea.Kind == M68kJitEaKind.DataRegister)
            {
                return operation == M68kJitOperation.Tst || size != M68kOperandSize.Long ? 4 : 6;
            }

            var baseCycles = operation == M68kJitOperation.Tst
                ? 4
                : size == M68kOperandSize.Long ? 12 : 8;
            return baseCycles + GetEaOperandCyclesForTiming(ea, size);
        }

        internal static int GetCompareCyclesForTiming(M68kDecodedEa source, M68kOperandSize size)
        {
            if (source.Kind is M68kJitEaKind.DataRegister or M68kJitEaKind.AddressRegister)
            {
                return size == M68kOperandSize.Long ? 6 : 4;
            }

            return (size == M68kOperandSize.Long ? 6 : 4) + GetEaOperandCyclesForTiming(source, size);
        }

        internal static int GetCompareAddressCyclesForTiming(M68kDecodedEa source, M68kOperandSize size)
        {
            if (source.Kind is M68kJitEaKind.DataRegister or M68kJitEaKind.AddressRegister)
            {
                return 6;
            }

            if (source.Kind == M68kJitEaKind.Immediate)
            {
                return size == M68kOperandSize.Long ? 14 : 10;
            }

            return 6 + GetEaOperandCyclesForTiming(source, size);
        }

        internal static int GetAddressArithmeticCyclesForTiming(M68kDecodedEa source, M68kOperandSize size)
        {
            if (source.Kind == M68kJitEaKind.Immediate)
            {
                return size == M68kOperandSize.Long ? 16 : 12;
            }

            if (source.Kind is M68kJitEaKind.DataRegister or M68kJitEaKind.AddressRegister)
            {
                return 8;
            }

            return (size == M68kOperandSize.Long ? 6 : 8) + GetEaOperandCyclesForTiming(source, size);
        }

        internal static int GetCmpiCyclesForTiming(M68kDecodedEa destination, M68kOperandSize size)
        {
            if (destination.Kind == M68kJitEaKind.DataRegister)
            {
                return size == M68kOperandSize.Long ? 14 : 8;
            }

            return (size == M68kOperandSize.Long ? 12 : 8) + GetEaOperandCyclesForTiming(destination, size);
        }

        internal static int GetAluEaToDataCyclesForTiming(M68kDecodedEa source, M68kOperandSize size)
        {
            if (source.Kind is M68kJitEaKind.DataRegister or M68kJitEaKind.AddressRegister)
            {
                return size == M68kOperandSize.Long ? 8 : 4;
            }

            if (source.Kind == M68kJitEaKind.Immediate && size == M68kOperandSize.Long)
            {
                return 16;
            }

            return (size == M68kOperandSize.Long ? 6 : 4) + GetEaOperandCyclesForTiming(source, size);
        }

        internal static int GetAluDataToEaCyclesForTiming(M68kDecodedEa destination, M68kOperandSize size)
        {
            if (destination.Kind == M68kJitEaKind.DataRegister)
            {
                return size == M68kOperandSize.Long ? 8 : 4;
            }

            return (size == M68kOperandSize.Long ? 12 : 8) + GetEaOperandCyclesForTiming(destination, size);
        }

        internal static int GetImmediateAluCyclesForTiming(M68kDecodedEa destination, M68kOperandSize size)
        {
            if (destination.Kind == M68kJitEaKind.DataRegister)
            {
                return size == M68kOperandSize.Long ? 16 : 8;
            }

            return (size == M68kOperandSize.Long ? 20 : 12) + GetEaOperandCyclesForTiming(destination, size);
        }

        internal static int GetBitOperationCyclesForTiming(
            M68kDecodedEa destination,
            int operation,
            uint bitValue,
            bool immediateBit)
            => GetBitOperationCycles(
                destination.Kind == M68kJitEaKind.DataRegister,
                GetEaOperandCyclesForTiming(destination, M68kOperandSize.Byte),
                operation,
                bitValue,
                immediateBit);

        private static int GetBitOperationCycles(
            bool dataRegister,
            int eaCycles,
            int operation,
            uint bitValue,
            bool immediateBit)
        {
            if (!dataRegister)
            {
                return (operation == 0
                    ? immediateBit ? 8 : 4
                    : immediateBit ? 12 : 8) + eaCycles;
            }

            if (operation == 0)
            {
                return immediateBit ? 10 : 6;
            }

            var baseCycles = immediateBit
                ? operation == 2 ? 12 : 10
                : operation == 2 ? 8 : 6;
            return (bitValue & 31) >= 16 ? baseCycles + 2 : baseCycles;
        }

        private static int GetMultiplyCoreCycles(uint sourceValue, bool signed)
            => M68kIntegerSemantics.GetMultiplyCoreCycles(sourceValue, signed);

        private static int GetDivideCoreCycles(uint dividend, ushort divisor, bool signed)
            => M68kIntegerSemantics.GetDivideCoreCycles(dividend, divisor, signed);

        private int GetCachedDivideCoreCycles(uint dividend, ushort divisor, bool signed)
        {
            var key = ((ulong)dividend << 17) | ((ulong)divisor << 1) | (signed ? 1UL : 0UL);
            var slot = (int)((dividend ^ (dividend >> 16) ^ divisor ^ (divisor >> 8) ^ (signed ? 1u : 0u)) & 7);
            ref var entry = ref _divideTimingCache[slot];
            if (entry.Key == key && entry.Cycles != 0)
            {
                return entry.Cycles;
            }

            var cycles = GetDivideCoreCycles(dividend, divisor, signed);
            entry = (key, cycles);
            return cycles;
        }

        // Operand timing is independent of architectural state and survives trace invalidation.
        [InlineArray(8)]
        private struct DivideTimingCache
        {
            private (ulong Key, int Cycles) _entry;
        }

        private static int GetDivideCycles(int sourceEaCycles, uint dividend, ushort divisor, bool signed)
            => M68kIntegerSemantics.GetDivideCycles(sourceEaCycles, dividend, divisor, signed);

        private static int GetByteWordEaOperandCycles(M68kDecodedEa ea)
        {
            return ea.Kind switch
            {
                M68kJitEaKind.DataRegister or M68kJitEaKind.AddressRegister => 0,
                M68kJitEaKind.Immediate => 4,
                M68kJitEaKind.AddressIndirect or M68kJitEaKind.AddressPostincrement => 4,
                M68kJitEaKind.AddressPredecrement => 6,
                M68kJitEaKind.AddressDisplacement => 8,
                M68kJitEaKind.AddressIndex => 10,
                M68kJitEaKind.AbsoluteWord or M68kJitEaKind.PcDisplacement => 8,
                M68kJitEaKind.AbsoluteLong or M68kJitEaKind.PcIndex => 12,
                _ => 0
            };
        }

        private static int GetLongEaOperandCycles(M68kDecodedEa ea)
        {
            return ea.Kind switch
            {
                M68kJitEaKind.DataRegister or M68kJitEaKind.AddressRegister => 0,
                M68kJitEaKind.Immediate => 8,
                M68kJitEaKind.AddressIndirect or M68kJitEaKind.AddressPostincrement => 8,
                M68kJitEaKind.AddressPredecrement => 10,
                M68kJitEaKind.AddressDisplacement => 12,
                M68kJitEaKind.AddressIndex => 14,
                M68kJitEaKind.AbsoluteWord or M68kJitEaKind.PcDisplacement => 12,
                M68kJitEaKind.AbsoluteLong or M68kJitEaKind.PcIndex => 16,
                _ => 0
            };
        }

        private delegate int CompiledTrace(M68kJitCore core, int maxInstructions, long targetCycle, IM68kInstructionBoundary boundary);

        private enum V2PendingFlags
        {
            None = 0,
            Logic = 1,
            Add = 2,
            Subtract = 3
        }

        private sealed class V2EmitContext
        {
            private static readonly PropertyInfo CoreStateProperty =
                typeof(M68kJitCore).GetProperty(nameof(M68kJitCore.State)) ??
                throw new MissingMemberException(typeof(M68kJitCore).FullName, nameof(M68kJitCore.State));
            private static readonly PropertyInfo DataRegistersProperty =
                typeof(M68kCpuState).GetProperty(nameof(M68kCpuState.D)) ??
                throw new MissingMemberException(typeof(M68kCpuState).FullName, nameof(M68kCpuState.D));
            private static readonly PropertyInfo AddressRegistersProperty =
                typeof(M68kCpuState).GetProperty(nameof(M68kCpuState.A)) ??
                throw new MissingMemberException(typeof(M68kCpuState).FullName, nameof(M68kCpuState.A));
            private static readonly PropertyInfo ProgramCounterProperty =
                typeof(M68kCpuState).GetProperty(nameof(M68kCpuState.ProgramCounter)) ??
                throw new MissingMemberException(typeof(M68kCpuState).FullName, nameof(M68kCpuState.ProgramCounter));
            private static readonly PropertyInfo CyclesProperty =
                typeof(M68kCpuState).GetProperty(nameof(M68kCpuState.Cycles)) ??
                throw new MissingMemberException(typeof(M68kCpuState).FullName, nameof(M68kCpuState.Cycles));
            private static readonly PropertyInfo StatusRegisterProperty =
                typeof(M68kCpuState).GetProperty(nameof(M68kCpuState.StatusRegister)) ??
                throw new MissingMemberException(typeof(M68kCpuState).FullName, nameof(M68kCpuState.StatusRegister));
            private static readonly PropertyInfo HaltedProperty =
                typeof(M68kCpuState).GetProperty(nameof(M68kCpuState.Halted)) ??
                throw new MissingMemberException(typeof(M68kCpuState).FullName, nameof(M68kCpuState.Halted));
            private static readonly PropertyInfo StoppedProperty =
                typeof(M68kCpuState).GetProperty(nameof(M68kCpuState.Stopped)) ??
                throw new MissingMemberException(typeof(M68kCpuState).FullName, nameof(M68kCpuState.Stopped));
            private static readonly PropertyInfo LastOpcodeProperty =
                typeof(M68kCpuState).GetProperty(nameof(M68kCpuState.LastOpcode)) ??
                throw new MissingMemberException(typeof(M68kCpuState).FullName, nameof(M68kCpuState.LastOpcode));
            private static readonly PropertyInfo LastInstructionProgramCounterProperty =
                typeof(M68kCpuState).GetProperty(nameof(M68kCpuState.LastInstructionProgramCounter)) ??
                throw new MissingMemberException(typeof(M68kCpuState).FullName, nameof(M68kCpuState.LastInstructionProgramCounter));
            private static readonly PropertyInfo M68040FpuProperty =
                typeof(M68kCpuState).GetProperty(
                    nameof(M68kCpuState.M68040Fpu),
                    BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new MissingMemberException(typeof(M68kCpuState).FullName, nameof(M68kCpuState.M68040Fpu));
            private static readonly PropertyInfo M68040FpsrProperty =
                typeof(M68040FpuState).GetProperty(nameof(M68040FpuState.Fpsr)) ??
                throw new MissingMemberException(typeof(M68040FpuState).FullName, nameof(M68040FpuState.Fpsr));
            private static readonly MethodInfo MaterializeFlags =
                typeof(M68kJitCore).GetMethod(nameof(MaterializeV2Flags), BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(MaterializeV2Flags));
            private static readonly MethodInfo RecordLazyWriteback =
                typeof(M68kJitCore).GetMethod(nameof(RecordV2LazyWriteback), BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(RecordV2LazyWriteback));
            private static readonly MethodInfo RecordZeroWaitTraceStats =
                typeof(M68kJitCore).GetMethod(nameof(RecordV2ZeroWaitTraceStats), BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(RecordV2ZeroWaitTraceStats));
            private static readonly FieldInfo CompiledM68040FpuExceptionPendingField =
                typeof(M68kJitCore).GetField(nameof(_compiledM68040FpuExceptionPending), BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_compiledM68040FpuExceptionPending));
            private static readonly MethodInfo RecordOutOfBlockSideExit =
                typeof(M68kJitCore).GetMethod(
                    nameof(RecordV2OutOfBlockSideExit),
                    BindingFlags.Instance | BindingFlags.NonPublic,
                    binder: null,
                    new[] { typeof(uint), typeof(uint), typeof(uint), typeof(int), typeof(bool) },
                    modifiers: null) ??
                throw new MissingMethodException(typeof(M68kJitCore).FullName, nameof(RecordV2OutOfBlockSideExit));
            private static readonly FieldInfo PendingOutOfBlockBranchField =
                typeof(M68kJitCore).GetField(nameof(_v2PendingOutOfBlockBranch), BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_v2PendingOutOfBlockBranch));
            private static readonly FieldInfo PendingOutOfBlockBranchRootField =
                typeof(M68kJitCore).GetField(nameof(_v2PendingOutOfBlockBranchRoot), BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_v2PendingOutOfBlockBranchRoot));
            private static readonly FieldInfo PendingOutOfBlockBranchTargetField =
                typeof(M68kJitCore).GetField(nameof(_v2PendingOutOfBlockBranchTarget), BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_v2PendingOutOfBlockBranchTarget));
            private static readonly FieldInfo PendingOutOfBlockBranchCodeStartField =
                typeof(M68kJitCore).GetField(nameof(_v2PendingOutOfBlockBranchCodeStart), BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_v2PendingOutOfBlockBranchCodeStart));
            private static readonly FieldInfo PendingOutOfBlockBranchByteLengthField =
                typeof(M68kJitCore).GetField(nameof(_v2PendingOutOfBlockBranchByteLength), BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_v2PendingOutOfBlockBranchByteLength));
            private static readonly FieldInfo PendingOutOfBlockBranchIsFallthroughField =
                typeof(M68kJitCore).GetField(nameof(_v2PendingOutOfBlockBranchIsFallthrough), BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new MissingFieldException(typeof(M68kJitCore).FullName, nameof(_v2PendingOutOfBlockBranchIsFallthrough));

            private readonly ILGenerator _il;

            private V2EmitContext(
                ILGenerator il,
                bool minimalCycleTiming,
                int liveDataRegisters,
                int liveAddressRegisters,
                int dirtyDataRegisters,
                int dirtyAddressRegisters)
            {
                _il = il;
                MinimalCycleTiming = minimalCycleTiming;
                LiveDataRegisters = liveDataRegisters | dirtyDataRegisters;
                LiveAddressRegisters = liveAddressRegisters | dirtyAddressRegisters;
                State = il.DeclareLocal(typeof(M68kCpuState));
                DataRegisterArray = il.DeclareLocal(typeof(uint[]));
                AddressRegisterArray = il.DeclareLocal(typeof(uint[]));
                DataRegisters = new LocalBuilder[8];
                AddressRegisters = new LocalBuilder[8];
                for (var i = 0; i < 8; i++)
                {
                    DataRegisters[i] = il.DeclareLocal(typeof(uint));
                    AddressRegisters[i] = il.DeclareLocal(typeof(uint));
                }

                ProgramCounter = il.DeclareLocal(typeof(uint));
                Cycles = il.DeclareLocal(typeof(long));
                StatusRegister = il.DeclareLocal(typeof(int));
                PendingKind = il.DeclareLocal(typeof(int));
                PendingDestination = il.DeclareLocal(typeof(uint));
                PendingSource = il.DeclareLocal(typeof(uint));
                PendingResult = il.DeclareLocal(typeof(uint));
                PendingSize = il.DeclareLocal(typeof(int));
                Executed = il.DeclareLocal(typeof(int));
                InstructionStartCycles = il.DeclareLocal(typeof(long));
                InstructionCycleFloor = il.DeclareLocal(typeof(long));
                M68000SlowWrite = il.DeclareLocal(typeof(bool));
                LastOpcode = il.DeclareLocal(typeof(int));
                LastInstructionProgramCounter = il.DeclareLocal(typeof(uint));
                PreviousLastOpcode = il.DeclareLocal(typeof(int));
                PreviousLastInstructionProgramCounter = il.DeclareLocal(typeof(uint));
                ZeroWaitReadRealFast = il.DeclareLocal(typeof(int));
                ZeroWaitReadRom = il.DeclareLocal(typeof(int));
                ZeroWaitReadOverlay = il.DeclareLocal(typeof(int));
                ZeroWaitWriteRealFast = il.DeclareLocal(typeof(int));
                ZeroWaitReadSlow = il.DeclareLocal(typeof(int));
                ZeroWaitWriteSlow = il.DeclareLocal(typeof(int));
                M68000DirectZeroWaitBankKinds = il.DeclareLocal(typeof(byte[]));
                M68000DirectZeroWaitBankOffsets = il.DeclareLocal(typeof(int[]));
                M68000DirectZeroWaitMemory = il.DeclareLocal(typeof(byte[]));
                M68000DirectZeroWaitBankShift = il.DeclareLocal(typeof(int));
                M68000DirectZeroWaitBankMask = il.DeclareLocal(typeof(int));
            }

            public LocalBuilder State { get; }

            public LocalBuilder DataRegisterArray { get; }

            public LocalBuilder AddressRegisterArray { get; }

            public LocalBuilder[] DataRegisters { get; }

            public LocalBuilder[] AddressRegisters { get; }

            public LocalBuilder ProgramCounter { get; }

            public LocalBuilder Cycles { get; }

            public LocalBuilder StatusRegister { get; }

            public LocalBuilder PendingKind { get; }

            public LocalBuilder PendingDestination { get; }

            public LocalBuilder PendingSource { get; }

            public LocalBuilder PendingResult { get; }

            public LocalBuilder PendingSize { get; }

            public LocalBuilder Executed { get; }

            public LocalBuilder InstructionStartCycles { get; }

            public LocalBuilder InstructionCycleFloor { get; }

            public LocalBuilder M68000SlowWrite { get; }

            public LocalBuilder LastOpcode { get; }

            public LocalBuilder LastInstructionProgramCounter { get; }

            public LocalBuilder PreviousLastOpcode { get; }

            public LocalBuilder PreviousLastInstructionProgramCounter { get; }

            public LocalBuilder ZeroWaitReadRealFast { get; }

            public LocalBuilder ZeroWaitReadRom { get; }

            public LocalBuilder ZeroWaitReadOverlay { get; }

            public LocalBuilder ZeroWaitWriteRealFast { get; }

            public LocalBuilder ZeroWaitReadSlow { get; }

            public LocalBuilder ZeroWaitWriteSlow { get; }

            public LocalBuilder M68000DirectZeroWaitBankKinds { get; }

            public LocalBuilder M68000DirectZeroWaitBankOffsets { get; }

            public LocalBuilder M68000DirectZeroWaitMemory { get; }

            public LocalBuilder M68000DirectZeroWaitBankShift { get; }

            public LocalBuilder M68000DirectZeroWaitBankMask { get; }

            public bool FastReadOnlyFailureEnabled { get; private set; }

            public Label FastReadOnlyFailureLabel { get; private set; }

            public bool ZeroWaitProbeEnabled { get; private set; } = true;

            public bool M68040TranslationChecksEnabled { get; private set; }
            public bool ReportM68040MemoryFaults { get; set; }
            public bool DeferOperandReadAddressUpdates { get; set; }

            public bool M68040DirectRamEnabled { get; private set; }

            public bool GuardCodeWrites { get; set; }
            public uint[]? CallGraphReturns { get; set; }

            private static readonly FieldInfo GuardedBatchMustExitField = typeof(M68kJitCore)
                .GetField(nameof(_guardedBatchMustExit), BindingFlags.Instance | BindingFlags.NonPublic)!;

            public bool UseM68020BriefIndexedAddressing { get; private set; }

            public bool M68000MemoryHelpers { get; private set; }

            public bool DeferredM68000CycleFloor { get; private set; }

            public LocalBuilder? PipelineDivideOperand { get; set; }

            public bool PreserveM68000Pipeline => PipelineDivideOperand != null;

            private static readonly MethodInfo BeginM68000PipelineInstruction = RequiredV2MemoryHelper(
                nameof(BeginM68000CompiledPipelineInstruction), typeof(uint), typeof(ushort),
                typeof(M68000CompiledMicrosequenceKind), typeof(int), typeof(ushort), typeof(long).MakeByRefType());
            private static readonly MethodInfo RetireM68000PipelineInstruction = RequiredV2MemoryHelper(
                nameof(RetireM68000CompiledPipelineInstruction), typeof(uint), typeof(long));
            private static readonly MethodInfo RetireM68000ShortBra = RequiredV2MemoryHelper(
                nameof(RetireM68000CompiledShortBra), typeof(uint), typeof(long));

            public int FpuExceptionDirtyDataRegisters { get; private set; }

            public int FpuExceptionDirtyAddressRegisters { get; private set; }

            public bool ZeroWaitStatsUsed { get; private set; }

            public bool MinimalCycleTiming { get; }

            public int LiveDataRegisters { get; }

            public int LiveAddressRegisters { get; }

            public static V2EmitContext Create(
                ILGenerator il,
                bool minimalCycleTiming,
                int liveDataRegisters,
                int liveAddressRegisters,
                int dirtyDataRegisters,
                int dirtyAddressRegisters)
                => new(
                    il,
                    minimalCycleTiming,
                    liveDataRegisters,
                    liveAddressRegisters,
                    dirtyDataRegisters,
                    dirtyAddressRegisters);

            public void SetZeroWaitProbe(bool enabled)
            {
                ZeroWaitProbeEnabled = enabled;
            }

            public void SetM68040TranslationChecks(bool enabled)
            {
                M68040TranslationChecksEnabled = enabled;
            }

            public void SetM68040DirectRamEnabled(bool enabled)
            {
                M68040DirectRamEnabled = enabled;
            }

            public void SetM68020BriefIndexedAddressing(bool enabled)
            {
                UseM68020BriefIndexedAddressing = enabled;
            }

            public void SetM68000MemoryHelpers(bool enabled)
            {
                M68000MemoryHelpers = enabled;
            }

            public void SetDeferredM68000CycleFloor(bool enabled)
            {
                DeferredM68000CycleFloor = enabled;
            }

            public void SetFpuExceptionRegisterWriteback(int dirtyDataRegisters, int dirtyAddressRegisters)
            {
                FpuExceptionDirtyDataRegisters = dirtyDataRegisters;
                FpuExceptionDirtyAddressRegisters = dirtyAddressRegisters;
            }

            public void EmitBranchToSlowForM68040Translation(LocalBuilder address, bool write, Label slowPath)
            {
                if (!M68040TranslationChecksEnabled)
                {
                    return;
                }

                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, address);
                _il.Emit(write ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ldloc, StatusRegister);
                _il.Emit(OpCodes.Call, CanBypassM68040DataTranslationMethod);
                _il.Emit(OpCodes.Brfalse, slowPath);
            }

            public void SetFastReadOnlyFailure(bool enabled, Label failureLabel)
            {
                FastReadOnlyFailureEnabled = enabled;
                FastReadOnlyFailureLabel = failureLabel;
            }

            public void EmitLoadProgramCounter()
            {
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, ProgramCounterProperty.GetMethod!);
            }

            public void EmitLoadState(
                uint root,
                Label returnZero,
                int loadDataRegisters = 0xFF,
                int loadAddressRegisters = 0xFF, bool checkEntry = true)
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Stfld, CompiledM68040FpuExceptionPendingField);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Call, CoreStateProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, State);
                if (checkEntry)
                {
                    EmitLoadProgramCounter();
                    EmitLoadUIntConstant(_il, root);
                    _il.Emit(OpCodes.Bne_Un, returnZero);
                }

                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, DataRegistersProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, DataRegisterArray);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, AddressRegistersProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, AddressRegisterArray);
                for (var i = 0; i < 8; i++)
                {
                    if ((loadDataRegisters & (1 << i)) != 0)
                    {
                        EmitLoadArrayElement(DataRegisterArray, i);
                        _il.Emit(OpCodes.Stloc, DataRegisters[i]);
                    }

                    if ((loadAddressRegisters & (1 << i)) != 0)
                    {
                        EmitLoadArrayElement(AddressRegisterArray, i);
                        _il.Emit(OpCodes.Stloc, AddressRegisters[i]);
                    }
                }

                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, CyclesProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, Cycles);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, StatusRegisterProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, StatusRegister);
                if (M68000MemoryHelpers)
                {
                    EmitLoadCoreField(M68000DirectZeroWaitBankKindsField, M68000DirectZeroWaitBankKinds);
                    EmitLoadCoreField(M68000DirectZeroWaitBankOffsetsField, M68000DirectZeroWaitBankOffsets);
                    EmitLoadCoreField(M68000DirectZeroWaitMemoryField, M68000DirectZeroWaitMemory);
                    EmitLoadCoreField(M68000DirectZeroWaitBankShiftField, M68000DirectZeroWaitBankShift);
                    EmitLoadCoreField(M68000DirectZeroWaitBankMaskField, M68000DirectZeroWaitBankMask);
                }
                EmitStoreInt(PendingKind, 0);
                EmitStoreInt(Executed, 0);
            }

            private void EmitLoadCoreField(FieldInfo field, LocalBuilder target)
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldfld, field);
                _il.Emit(OpCodes.Stloc, target);
            }

            public void EmitCanContinue(Label exit)
            {
                // Finish the current instruction before a timed transfer changes
                // the motherboard deadline or DMA alters decoded code.
                if (GuardCodeWrites)
                {
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldfld, GuardedBatchMustExitField);
                    _il.Emit(OpCodes.Brtrue, exit);
                }
                _il.Emit(OpCodes.Ldloc, Executed);
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Bge, exit);
                _il.Emit(OpCodes.Ldloc, Cycles);
                _il.Emit(OpCodes.Ldarg_2);
                _il.Emit(OpCodes.Bge, exit);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, HaltedProperty.GetMethod!);
                _il.Emit(OpCodes.Brtrue, exit);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, StoppedProperty.GetMethod!);
                _il.Emit(OpCodes.Brtrue, exit);
            }

            public void EmitCanContinuePure(Label exit)
            {
                _il.Emit(OpCodes.Ldloc, Executed);
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Bge, exit);
                _il.Emit(OpCodes.Ldloc, Cycles);
                _il.Emit(OpCodes.Ldarg_2);
                _il.Emit(OpCodes.Bge, exit);
            }

            public void EmitReturnZeroIfNoInstructions(Label returnZero)
            {
                _il.Emit(OpCodes.Ldloc, Executed);
                _il.Emit(OpCodes.Brfalse, returnZero);
            }

            public void EmitM68000AlignmentGuard(M68kDecodedInstruction instruction, Label exit)
                => M68kJitAlignmentEmitter.Emit(
                    _il,
                    instruction,
                    register => EmitLoadDataRegister(register, M68kOperandSize.Long),
                    EmitLoadAddressRegister,
                    exit);

            public void EmitBeginM68000PipelineInstruction(M68kDecodedInstruction instruction, Label exit)
            {
                _il.Emit(OpCodes.Ldloc, Cycles);
                _il.Emit(OpCodes.Stloc, InstructionStartCycles);
                _il.Emit(OpCodes.Ldarg_0);
                EmitLoadUIntConstant(_il, instruction.ProgramCounter);
                _il.Emit(OpCodes.Ldc_I4, instruction.Opcode);
                _il.Emit(OpCodes.Ldc_I4, (int)GetClassicM68000MicrosequenceCore(in instruction).Kind);
                _il.Emit(OpCodes.Ldc_I4, instruction.ExtensionCount);
                _il.Emit(OpCodes.Ldc_I4, instruction.Extension0);
                _il.Emit(OpCodes.Ldloca_S, Cycles);
                _il.Emit(OpCodes.Call, BeginM68000PipelineInstruction);
                _il.Emit(OpCodes.Brfalse, exit);
            }

            public void EmitRetireM68000PipelineInstruction(bool shortBranch)
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, ProgramCounter);
                _il.Emit(OpCodes.Ldloc, Cycles);
                _il.Emit(OpCodes.Call, shortBranch ? RetireM68000ShortBra : RetireM68000PipelineInstruction);
                _il.Emit(OpCodes.Stloc, Cycles);
            }

            public void EmitStartInstruction(M68kDecodedInstruction instruction)
                => EmitStartInstruction(instruction.ProgramCounter, instruction.Opcode, instruction.Length);

            public void EmitStartInstruction(uint programCounter, ushort opcode, int length)
            {
                if (!DeferredM68000CycleFloor && !PreserveM68000Pipeline)
                {
                    _il.Emit(OpCodes.Ldloc, Cycles);
                    _il.Emit(OpCodes.Stloc, InstructionStartCycles);
                }
                EmitLoadUIntConstant(_il, programCounter);
                _il.Emit(OpCodes.Stloc, LastInstructionProgramCounter);
                _il.Emit(OpCodes.Ldc_I4, opcode);
                _il.Emit(OpCodes.Stloc, LastOpcode);
                EmitLoadUIntConstant(_il, Normalize(programCounter + (uint)length));
                _il.Emit(OpCodes.Stloc, ProgramCounter);
                _il.Emit(OpCodes.Ldloc, Executed);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, Executed);
                EmitStoreBool(M68000SlowWrite, false);
            }

            public void EmitSaveFastReadFailureBookkeeping()
            {
                _il.Emit(OpCodes.Ldloc, LastOpcode);
                _il.Emit(OpCodes.Stloc, PreviousLastOpcode);
                _il.Emit(OpCodes.Ldloc, LastInstructionProgramCounter);
                _il.Emit(OpCodes.Stloc, PreviousLastInstructionProgramCounter);
            }

            public void EmitRollbackFastReadFailure(uint programCounter, Label returnZero)
            {
                _il.Emit(OpCodes.Ldloc, Executed);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Stloc, Executed);
                EmitLoadUIntConstant(_il, programCounter);
                _il.Emit(OpCodes.Stloc, ProgramCounter);
                _il.Emit(OpCodes.Ldloc, PreviousLastOpcode);
                _il.Emit(OpCodes.Stloc, LastOpcode);
                _il.Emit(OpCodes.Ldloc, PreviousLastInstructionProgramCounter);
                _il.Emit(OpCodes.Stloc, LastInstructionProgramCounter);
                _il.Emit(OpCodes.Ldloc, Executed);
                _il.Emit(OpCodes.Brfalse, returnZero);
            }

            public void EmitStoreInstructionContext()
            {
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Ldloc, ProgramCounter);
                _il.Emit(OpCodes.Call, ProgramCounterProperty.SetMethod!);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Ldloc, Cycles);
                _il.Emit(OpCodes.Call, CyclesProperty.SetMethod!);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Ldloc, LastOpcode);
                _il.Emit(OpCodes.Conv_U2);
                _il.Emit(OpCodes.Call, LastOpcodeProperty.SetMethod!);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Ldloc, LastInstructionProgramCounter);
                _il.Emit(OpCodes.Call, LastInstructionProgramCounterProperty.SetMethod!);
            }

            public void EmitWriteback(int dirtyDataRegisters, int dirtyAddressRegisters)
                => EmitStoreState(recordLazyWriteback: true, dirtyDataRegisters, dirtyAddressRegisters);

            public void EmitStoreState(bool recordLazyWriteback)
                => EmitStoreState(recordLazyWriteback, dirtyDataRegisters: 0xFF, dirtyAddressRegisters: 0xFF);

            public void EmitStoreFpuRegisterState()
                => EmitStoreState(
                    recordLazyWriteback: false,
                    FpuExceptionDirtyDataRegisters,
                    FpuExceptionDirtyAddressRegisters);

            private void EmitStoreState(bool recordLazyWriteback, int dirtyDataRegisters, int dirtyAddressRegisters)
            {
                EmitMaterializePendingFlags();
                dirtyDataRegisters &= LiveDataRegisters;
                dirtyAddressRegisters &= LiveAddressRegisters;
                for (var i = 0; i < 8; i++)
                {
                    if ((dirtyDataRegisters & (1 << i)) != 0)
                    {
                        _il.Emit(OpCodes.Ldloc, DataRegisterArray);
                        _il.Emit(OpCodes.Ldc_I4, i);
                        _il.Emit(OpCodes.Ldloc, DataRegisters[i]);
                        _il.Emit(OpCodes.Stelem_I4);
                    }

                    if ((dirtyAddressRegisters & (1 << i)) != 0)
                    {
                        if (i == 7 && M68000MemoryHelpers && CallGraphReturns is { Length: > 0 })
                        {
                            _il.Emit(OpCodes.Ldloc, State);
                            _il.Emit(OpCodes.Ldloc, AddressRegisters[i]);
                            _il.Emit(OpCodes.Call, typeof(M68kCpuState).GetMethod(nameof(M68kCpuState.SetActiveStackPointer))!);
                        }
                        else
                        {
                            _il.Emit(OpCodes.Ldloc, AddressRegisterArray);
                            _il.Emit(OpCodes.Ldc_I4, i);
                            _il.Emit(OpCodes.Ldloc, AddressRegisters[i]);
                            _il.Emit(OpCodes.Stelem_I4);
                        }
                    }
                }

                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Ldloc, ProgramCounter);
                _il.Emit(OpCodes.Call, ProgramCounterProperty.SetMethod!);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Ldloc, Cycles);
                _il.Emit(OpCodes.Call, CyclesProperty.SetMethod!);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Ldloc, StatusRegister);
                _il.Emit(OpCodes.Conv_U2);
                _il.Emit(OpCodes.Call, StatusRegisterProperty.SetMethod!);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Ldloc, LastOpcode);
                _il.Emit(OpCodes.Conv_U2);
                _il.Emit(OpCodes.Call, LastOpcodeProperty.SetMethod!);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Ldloc, LastInstructionProgramCounter);
                _il.Emit(OpCodes.Call, LastInstructionProgramCounterProperty.SetMethod!);
                EmitRecordZeroWaitTraceStats();
                if (recordLazyWriteback)
                {
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Call, RecordLazyWriteback);
                }
            }

            public void EmitReloadState()
            {
                for (var i = 0; i < 8; i++)
                {
                    if ((LiveDataRegisters & (1 << i)) != 0)
                    {
                        EmitLoadArrayElement(DataRegisterArray, i);
                        _il.Emit(OpCodes.Stloc, DataRegisters[i]);
                    }

                    if ((LiveAddressRegisters & (1 << i)) != 0)
                    {
                        EmitLoadArrayElement(AddressRegisterArray, i);
                        _il.Emit(OpCodes.Stloc, AddressRegisters[i]);
                    }
                }

                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, ProgramCounterProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, ProgramCounter);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, CyclesProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, Cycles);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, StatusRegisterProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, StatusRegister);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, LastOpcodeProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, LastOpcode);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, LastInstructionProgramCounterProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, LastInstructionProgramCounter);
                EmitStoreInt(PendingKind, 0);
            }

            public void EmitReloadFpuRegisterState()
            {
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, ProgramCounterProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, ProgramCounter);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, CyclesProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, Cycles);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, StatusRegisterProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, StatusRegister);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, LastOpcodeProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, LastOpcode);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, LastInstructionProgramCounterProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, LastInstructionProgramCounter);
                EmitStoreInt(PendingKind, 0);
            }

            public void EmitEvaluateFpuCondition(int condition)
            {
                var fpsr = _il.DeclareLocal(typeof(uint));
                var normal = _il.DefineLabel();
                var done = _il.DefineLabel();

                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, M68040FpuProperty.GetMethod!);
                _il.Emit(OpCodes.Call, M68040FpsrProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, fpsr);

                if ((condition & 0x10) != 0)
                {
                    _il.Emit(OpCodes.Ldloc, fpsr);
                    EmitLoadUIntConstant(_il, M68040FpuState.ConditionNan);
                    _il.Emit(OpCodes.And);
                    _il.Emit(OpCodes.Brfalse, normal);
                    _il.Emit(OpCodes.Ldc_I4_2);
                    _il.Emit(OpCodes.Br, done);
                    _il.MarkLabel(normal);
                }

                _il.Emit(OpCodes.Ldc_I4, GetM68040FpuConditionTruthMask(condition));
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Ldloc, fpsr);
                _il.Emit(OpCodes.Ldc_I4, 24);
                _il.Emit(OpCodes.Shr_Un);
                _il.Emit(OpCodes.Ldc_I4, 0x0F);
                _il.Emit(OpCodes.And);
                _il.Emit(OpCodes.Shl);
                _il.Emit(OpCodes.And);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Cgt_Un);
                _il.MarkLabel(done);
            }

            public void EmitBranchToFpuRegisterExceptionalExit(Label exceptionalExit)
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldfld, CompiledM68040FpuExceptionPendingField);
                _il.Emit(OpCodes.Brtrue, exceptionalExit);
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, ProgramCounterProperty.GetMethod!);
                _il.Emit(OpCodes.Ldloc, ProgramCounter);
                _il.Emit(OpCodes.Bne_Un, exceptionalExit);
            }

            public void EmitCheckCondition(int condition)
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, StatusRegister);
                _il.Emit(OpCodes.Ldloc, PendingKind);
                _il.Emit(OpCodes.Ldloc, PendingDestination);
                _il.Emit(OpCodes.Ldloc, PendingSource);
                _il.Emit(OpCodes.Ldloc, PendingResult);
                _il.Emit(OpCodes.Ldloc, PendingSize);
                _il.Emit(OpCodes.Ldc_I4, condition);
                _il.Emit(OpCodes.Call, CheckV2ConditionFromPendingFlagsMethod);
            }

            public void EmitIncrementZeroWaitRead(LocalBuilder targetKind)
            {
                ZeroWaitStatsUsed = true;
                var rom = _il.DefineLabel();
                var overlay = _il.DefineLabel();
                var done = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, targetKind);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Beq, rom);
                _il.Emit(OpCodes.Ldloc, targetKind);
                _il.Emit(OpCodes.Ldc_I4_2);
                _il.Emit(OpCodes.Beq, overlay);
                EmitIncrementLocal(ZeroWaitReadRealFast);
                _il.Emit(OpCodes.Br, done);
                _il.MarkLabel(rom);
                EmitIncrementLocal(ZeroWaitReadRom);
                _il.Emit(OpCodes.Br, done);
                _il.MarkLabel(overlay);
                EmitIncrementLocal(ZeroWaitReadOverlay);
                _il.MarkLabel(done);
            }

            public void EmitIncrementZeroWaitReadRealFast()
            {
                ZeroWaitStatsUsed = true;
                EmitIncrementLocal(ZeroWaitReadRealFast);
            }

            public void EmitIncrementZeroWaitWriteRealFast()
            {
                ZeroWaitStatsUsed = true;
                EmitIncrementLocal(ZeroWaitWriteRealFast);
            }

            public void EmitIncrementZeroWaitSlowRead()
            {
                ZeroWaitStatsUsed = true;
                EmitIncrementLocal(ZeroWaitReadSlow);
            }

            public void EmitIncrementZeroWaitSlowWrite()
            {
                ZeroWaitStatsUsed = true;
                EmitIncrementLocal(ZeroWaitWriteSlow);
            }

            public void EmitReloadCycles()
            {
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Call, CyclesProperty.GetMethod!);
                _il.Emit(OpCodes.Stloc, Cycles);
            }

            public void EmitStoreCycles()
            {
                _il.Emit(OpCodes.Ldloc, State);
                _il.Emit(OpCodes.Ldloc, Cycles);
                _il.Emit(OpCodes.Call, CyclesProperty.SetMethod!);
            }

            public void EmitBeginCoreInstructionCycleFloor()
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, DeferredM68000CycleFloor ? Cycles : InstructionStartCycles);
                _il.Emit(OpCodes.Call, BeginCompiledInstructionCycleFloorMethod);
            }

            public void EmitLoadDataRegister(int register, M68kOperandSize size)
            {
                _il.Emit(OpCodes.Ldloc, DataRegisters[register]);
                EmitLoadUIntConstant(_il, M68kCpuState.Mask(size));
                _il.Emit(OpCodes.And);
            }

            public void EmitLoadAddressRegister(int register)
            {
                _il.Emit(OpCodes.Ldloc, AddressRegisters[register]);
            }

            public void EmitStoreDataRegister(int register, LocalBuilder value, M68kOperandSize size)
            {
                if (size == M68kOperandSize.Long)
                {
                    _il.Emit(OpCodes.Ldloc, value);
                    _il.Emit(OpCodes.Stloc, DataRegisters[register]);
                    return;
                }

                _il.Emit(OpCodes.Ldloc, DataRegisters[register]);
                EmitLoadUIntConstant(_il, ~M68kCpuState.Mask(size));
                _il.Emit(OpCodes.And);
                _il.Emit(OpCodes.Ldloc, value);
                EmitLoadUIntConstant(_il, M68kCpuState.Mask(size));
                _il.Emit(OpCodes.And);
                _il.Emit(OpCodes.Or);
                _il.Emit(OpCodes.Stloc, DataRegisters[register]);
            }

            public void EmitStoreAddressRegister(int register, LocalBuilder value)
            {
                _il.Emit(OpCodes.Ldloc, value);
                _il.Emit(OpCodes.Stloc, AddressRegisters[register]);
            }

            public void EmitSetPendingLogic(LocalBuilder result, M68kOperandSize size)
            {
                if (OmitRegisterRunArithmeticFlags)
                    return;

                EmitStoreInt(PendingKind, (int)V2PendingFlags.Logic);
                EmitStoreUInt(PendingDestination, 0);
                EmitStoreUInt(PendingSource, 0);
                _il.Emit(OpCodes.Ldloc, result);
                _il.Emit(OpCodes.Stloc, PendingResult);
                EmitStoreInt(PendingSize, (int)size);
            }

            public void EmitSetPendingArithmetic(
                V2PendingFlags kind,
                LocalBuilder destination,
                LocalBuilder source,
                LocalBuilder result,
                M68kOperandSize size,
                bool setExtend)
            {
                if (setExtend && !OmitRegisterRunExtend)
                {
                    // MOVE and CMP can replace the pending flags without changing X.
                    // Keep X in the live status register before another opcode does that.
                    _il.Emit(OpCodes.Ldloc, StatusRegister);
                    _il.Emit(OpCodes.Ldc_I4, ~M68kCpuState.Extend);
                    _il.Emit(OpCodes.And);
                    var add = kind == V2PendingFlags.Add;
                    EmitLoadMaskedArithmeticOperand(add ? result : destination, size);
                    EmitLoadMaskedArithmeticOperand(add ? destination : source, size);
                    _il.Emit(OpCodes.Clt_Un);
                    _il.Emit(OpCodes.Ldc_I4, (int)M68kCpuState.Extend);
                    _il.Emit(OpCodes.Mul);
                    _il.Emit(OpCodes.Or);
                    _il.Emit(OpCodes.Stloc, StatusRegister);
                }

                if (OmitRegisterRunArithmeticFlags)
                    return;

                EmitStoreInt(PendingKind, (int)kind);
                _il.Emit(OpCodes.Ldloc, destination);
                _il.Emit(OpCodes.Stloc, PendingDestination);
                _il.Emit(OpCodes.Ldloc, source);
                _il.Emit(OpCodes.Stloc, PendingSource);
                _il.Emit(OpCodes.Ldloc, result);
                _il.Emit(OpCodes.Stloc, PendingResult);
                EmitStoreInt(PendingSize, (int)size);
            }

            private void EmitLoadMaskedArithmeticOperand(LocalBuilder operand, M68kOperandSize size)
            {
                _il.Emit(OpCodes.Ldloc, operand);
                if (size != M68kOperandSize.Long)
                {
                    EmitLoadUIntConstant(_il, M68kCpuState.Mask(size));
                    _il.Emit(OpCodes.And);
                }
            }

            public void EmitMaterializePendingFlags()
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, StatusRegister);
                _il.Emit(OpCodes.Ldloc, PendingKind);
                _il.Emit(OpCodes.Ldloc, PendingDestination);
                _il.Emit(OpCodes.Ldloc, PendingSource);
                _il.Emit(OpCodes.Ldloc, PendingResult);
                _il.Emit(OpCodes.Ldloc, PendingSize);
                _il.Emit(OpCodes.Call, MaterializeFlags);
                _il.Emit(OpCodes.Stloc, StatusRegister);
                EmitStoreInt(PendingKind, 0);
            }

            private void EmitRecordZeroWaitTraceStats()
            {
                if (!ZeroWaitStatsUsed)
                {
                    return;
                }

                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, ZeroWaitReadRealFast);
                _il.Emit(OpCodes.Ldloc, ZeroWaitReadRom);
                _il.Emit(OpCodes.Ldloc, ZeroWaitReadOverlay);
                _il.Emit(OpCodes.Ldloc, ZeroWaitWriteRealFast);
                _il.Emit(OpCodes.Ldloc, ZeroWaitReadSlow);
                _il.Emit(OpCodes.Ldloc, ZeroWaitWriteSlow);
                _il.Emit(OpCodes.Call, RecordZeroWaitTraceStats);
                EmitStoreInt(ZeroWaitReadRealFast, 0);
                EmitStoreInt(ZeroWaitReadRom, 0);
                EmitStoreInt(ZeroWaitReadOverlay, 0);
                EmitStoreInt(ZeroWaitWriteRealFast, 0);
                EmitStoreInt(ZeroWaitReadSlow, 0);
                EmitStoreInt(ZeroWaitWriteSlow, 0);
            }

            public bool EmitRegisterRun { get; set; }
            public bool OmitRegisterRunArithmeticFlags { get; set; }
            public bool OmitRegisterRunExtend { get; set; }

            public void EmitGetRegisterRunBudget(LocalBuilder budget)
            {
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Ldloc, Executed);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Conv_I8);
                _il.Emit(OpCodes.Ldarg_2);
                _il.Emit(OpCodes.Ldloc, Cycles);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Call, typeof(Math).GetMethod(nameof(Math.Min), [typeof(long), typeof(long)])!);
                _il.Emit(OpCodes.Stloc, budget);
            }

            public void EmitRetireRegisterRun(M68kDecodedInstruction last, int count)
            {
                EmitStoreUInt(LastInstructionProgramCounter, last.ProgramCounter);
                EmitStoreInt(LastOpcode, last.Opcode);
                EmitSetProgramCounter(GetInstructionFallthrough(last));
                _il.Emit(OpCodes.Ldloc, Cycles);
                _il.Emit(OpCodes.Ldc_I8, (long)count);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, Cycles);
                _il.Emit(OpCodes.Ldloc, Executed);
                _il.Emit(OpCodes.Ldc_I4, count);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, Executed);
            }

            public void EmitAddCycles(int cycles)
            {
                if (EmitRegisterRun)
                    return;


                if (DeferredM68000CycleFloor)
                {
                    // A pure M68000 V2 batch has no bus phase that can move the local
                    // clock past the architectural floor. Accumulate its compile-time
                    // floor directly and write it back once when the trace exits.
                    _il.Emit(OpCodes.Ldloc, Cycles);
                    _il.Emit(OpCodes.Ldc_I8, MinimalCycleTiming ? 1L : cycles);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stloc, Cycles);
                    return;
                }

                var done = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, InstructionStartCycles);
                _il.Emit(OpCodes.Ldc_I8, MinimalCycleTiming ? 1L : cycles);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, InstructionCycleFloor);
                _il.Emit(OpCodes.Ldloc, Cycles);
                _il.Emit(OpCodes.Ldloc, InstructionCycleFloor);
                _il.Emit(OpCodes.Bge, done);
                _il.Emit(OpCodes.Ldloc, InstructionCycleFloor);
                _il.Emit(OpCodes.Stloc, Cycles);
                _il.MarkLabel(done);
            }

            public void EmitMarkM68000SlowWrite()
            {
                EmitStoreBool(M68000SlowWrite, true);
            }

            public void EmitCompleteM68000SlowWriteRetirement()
            {
                if (EmitRegisterRun)
                    return;


                var done = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, M68000SlowWrite);
                _il.Emit(OpCodes.Brfalse, done);
                _il.Emit(OpCodes.Ldloc, Cycles);
                _il.Emit(OpCodes.Ldc_I8, 4L);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, Cycles);
                _il.MarkLabel(done);
            }

            public void EmitAddCycles(LocalBuilder cycles)
            {
                if (DeferredM68000CycleFloor)
                {
                    // Variable internal timings (for example MUL/DIV) still cannot be
                    // constrained by a bus phase in a pure batch, so add the calculated
                    // floor without emitting a comparison branch.
                    _il.Emit(OpCodes.Ldloc, Cycles);
                    if (MinimalCycleTiming)
                    {
                        _il.Emit(OpCodes.Ldc_I8, 1L);
                    }
                    else
                    {
                        _il.Emit(OpCodes.Ldloc, cycles);
                        _il.Emit(OpCodes.Conv_I8);
                    }

                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stloc, Cycles);
                    return;
                }

                var done = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, InstructionStartCycles);
                if (MinimalCycleTiming)
                {
                    _il.Emit(OpCodes.Ldc_I8, 1L);
                }
                else
                {
                    _il.Emit(OpCodes.Ldloc, cycles);
                    _il.Emit(OpCodes.Conv_I8);
                }

                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, InstructionCycleFloor);
                _il.Emit(OpCodes.Ldloc, Cycles);
                _il.Emit(OpCodes.Ldloc, InstructionCycleFloor);
                _il.Emit(OpCodes.Bge, done);
                _il.Emit(OpCodes.Ldloc, InstructionCycleFloor);
                _il.Emit(OpCodes.Stloc, Cycles);
                _il.MarkLabel(done);
            }

            public void EmitSetProgramCounter(uint value)
            {
                EmitLoadUIntConstant(_il, Normalize(value));
                _il.Emit(OpCodes.Stloc, ProgramCounter);
            }

            public void EmitSetProgramCounter(LocalBuilder value)
            {
                _il.Emit(OpCodes.Ldloc, value);
                _il.Emit(OpCodes.Stloc, ProgramCounter);
            }

            public void EmitRecordOutOfBlockSideExit(uint root, uint target, uint codeStart, int byteLength, bool isFallthrough)
            {
                _il.Emit(OpCodes.Ldarg_0);
                EmitLoadUIntConstant(_il, root);
                EmitLoadUIntConstant(_il, target);
                EmitLoadUIntConstant(_il, codeStart);
                _il.Emit(OpCodes.Ldc_I4, byteLength);
                _il.Emit(isFallthrough ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Call, RecordOutOfBlockSideExit);
            }

            public void EmitRecordOutOfBlockSideExit(uint root, LocalBuilder target, uint codeStart, int byteLength, bool isFallthrough)
            {
                _il.Emit(OpCodes.Ldarg_0);
                EmitLoadUIntConstant(_il, root);
                _il.Emit(OpCodes.Ldloc, target);
                EmitLoadUIntConstant(_il, codeStart);
                _il.Emit(OpCodes.Ldc_I4, byteLength);
                _il.Emit(isFallthrough ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Call, RecordOutOfBlockSideExit);
            }

            public void EmitMarkOutOfBlockBranchExit(uint root, uint target, uint codeStart, int byteLength, bool isFallthrough)
            {
                EmitMarkOutOfBlockBranchHeader(root);
                _il.Emit(OpCodes.Ldarg_0);
                EmitLoadUIntConstant(_il, target);
                _il.Emit(OpCodes.Stfld, PendingOutOfBlockBranchTargetField);
                EmitMarkOutOfBlockBranchFooter(codeStart, byteLength, isFallthrough);
            }

            public void EmitMarkOutOfBlockBranchExit(uint root, LocalBuilder target, uint codeStart, int byteLength, bool isFallthrough)
            {
                EmitMarkOutOfBlockBranchHeader(root);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, target);
                _il.Emit(OpCodes.Stfld, PendingOutOfBlockBranchTargetField);
                EmitMarkOutOfBlockBranchFooter(codeStart, byteLength, isFallthrough);
            }

            private void EmitMarkOutOfBlockBranchHeader(uint root)
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Stfld, PendingOutOfBlockBranchField);
                _il.Emit(OpCodes.Ldarg_0);
                EmitLoadUIntConstant(_il, root);
                _il.Emit(OpCodes.Stfld, PendingOutOfBlockBranchRootField);
            }

            private void EmitMarkOutOfBlockBranchFooter(uint codeStart, int byteLength, bool isFallthrough)
            {
                _il.Emit(OpCodes.Ldarg_0);
                EmitLoadUIntConstant(_il, codeStart);
                _il.Emit(OpCodes.Stfld, PendingOutOfBlockBranchCodeStartField);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldc_I4, byteLength);
                _il.Emit(OpCodes.Stfld, PendingOutOfBlockBranchByteLengthField);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(isFallthrough ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Stfld, PendingOutOfBlockBranchIsFallthroughField);
            }

            private void EmitLoadArrayElement(LocalBuilder array, int index)
            {
                _il.Emit(OpCodes.Ldloc, array);
                _il.Emit(OpCodes.Ldc_I4, index);
                _il.Emit(OpCodes.Ldelem_U4);
            }

            private void EmitStoreInt(LocalBuilder local, int value)
            {
                _il.Emit(OpCodes.Ldc_I4, value);
                _il.Emit(OpCodes.Stloc, local);
            }

            private void EmitStoreUInt(LocalBuilder local, uint value)
            {
                EmitLoadUIntConstant(_il, value);
                _il.Emit(OpCodes.Stloc, local);
            }

            private void EmitStoreBool(LocalBuilder local, bool value)
            {
                _il.Emit(value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Stloc, local);
            }

            private void EmitIncrementLocal(LocalBuilder local)
            {
                _il.Emit(OpCodes.Ldloc, local);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, local);
            }
        }

        private enum V2TraceTier
        {
            None = 0,
            Tier0 = 1,
            Tier1 = 2,
            Tier2 = 3,
            Tier3 = 4
        }

        private enum V2TraceRejectionReason
        {
            None = 0,
            Disabled,
            NoBus,
            ChipRam,
            HostTrap,
            DecodeFailure,
            UnsupportedOperation,
            UnsupportedEa,
            Budget,
            Empty
        }

        private readonly struct V2TraceCompilation
        {
            public V2TraceCompilation(
                CompiledTrace compiled,
                V2TraceTier tier,
                M68kDecodedInstruction[] instructions,
                uint codeStart,
                int byteLength,
                bool hasInternalLoop,
                bool pureCpuBatchEligible)
            {
                Compiled = compiled;
                Tier = tier;
                Instructions = instructions;
                CodeStart = codeStart;
                ByteLength = byteLength;
                HasInternalLoop = hasInternalLoop;
                PureCpuBatchEligible = pureCpuBatchEligible;
            }

            public bool IsEmpty => Compiled == null;

            public CompiledTrace? Compiled { get; }

            public V2TraceTier Tier { get; }

            public M68kDecodedInstruction[] Instructions { get; }

            public uint CodeStart { get; }

            public int ByteLength { get; }

            public int InstructionCount => Instructions?.Length ?? 0;

            public bool HasInternalLoop { get; }

            public bool PureCpuBatchEligible { get; }
        }

        private readonly struct V2TracePlan
        {
            public V2TracePlan(
                V2TraceTier tier,
                M68kDecodedInstruction[] instructions,
                uint codeStart,
                int byteLength,
                bool hasInternalLoop,
                bool pureCpuBatchEligible,
                bool fastReadOnlyBatchEligible,
                uint[] externalHandoffTargets,
                bool workerGraphExpanded = false)
            {
                Tier = tier;
                Instructions = instructions;
                CodeStart = codeStart;
                ByteLength = byteLength;
                HasInternalLoop = hasInternalLoop;
                PureCpuBatchEligible = pureCpuBatchEligible;
                FastReadOnlyBatchEligible = fastReadOnlyBatchEligible;
                ExternalHandoffTargets = externalHandoffTargets;
                WorkerGraphExpanded = workerGraphExpanded;
            }

            public bool IsEmpty => Instructions == null || Instructions.Length == 0;

            public V2TraceTier Tier { get; }

            public M68kDecodedInstruction[] Instructions { get; }

            public uint CodeStart { get; }

            public int ByteLength { get; }

            public int InstructionCount => Instructions?.Length ?? 0;

            public bool HasInternalLoop { get; }

            public bool PureCpuBatchEligible { get; }

            public bool FastReadOnlyBatchEligible { get; }

            public uint[] ExternalHandoffTargets { get; }

            public bool WorkerGraphExpanded { get; }
        }

        private enum M68kJitCompileReason
        {
            HotRoot,
            Promotion,
            GraphHole,
            Handoff,
            BranchPressure
        }

        private enum M68kJitCompileKind
        {
            Trace,
            Promotion,
            FastRamFusion
        }

        private enum M68kTraceDelegatePolicy
        {
            Default,
            V2Only
        }

        private enum M68kJitFallbackReason
        {
            Unknown,
            CacheState,
            IneligibleAddress,
            NoTrace,
            Warming,
            Blacklisted,
            GenerationMismatch,
            V2ExecuteZero,
            PureBatchExecuteZero,
            NoCompiledDelegate,
            V2OnlyNoBatch,
            ClassicSideExit,
            ExactM68000Pipeline,
            M68040Translation,
            Stopped
        }

        private enum M68kAsyncJitQueueResult
        {
            Queued,
            DedupedPending,
            DedupedCompiling,
            Dropped
        }

        private readonly struct M68kJitFallbackInstructionKey : IEquatable<M68kJitFallbackInstructionKey>
        {
            public M68kJitFallbackInstructionKey(M68kJitFallbackReason reason, string cause)
            {
                Reason = reason;
                Cause = cause;
            }

            public M68kJitFallbackReason Reason { get; }

            public string Cause { get; }

            public bool Equals(M68kJitFallbackInstructionKey other)
                => Reason == other.Reason && string.Equals(Cause, other.Cause, StringComparison.Ordinal);

            public override bool Equals(object? obj)
                => obj is M68kJitFallbackInstructionKey other && Equals(other);

            public override int GetHashCode()
                => HashCode.Combine(Reason, StringComparer.Ordinal.GetHashCode(Cause));
        }

        private readonly struct M68kJitFallbackRootKey : IEquatable<M68kJitFallbackRootKey>
        {
            public M68kJitFallbackRootKey(M68kJitFallbackReason reason, ulong causeKey)
            {
                Reason = reason;
                CauseKey = causeKey;
            }

            public M68kJitFallbackReason Reason { get; }

            public ulong CauseKey { get; }

            public bool Equals(M68kJitFallbackRootKey other)
                => Reason == other.Reason && CauseKey == other.CauseKey;

            public override bool Equals(object? obj)
                => obj is M68kJitFallbackRootKey other && Equals(other);

            public override int GetHashCode()
                => HashCode.Combine(Reason, CauseKey);
        }

        private readonly struct M68kJitCompileKey : IEquatable<M68kJitCompileKey>
        {
            public M68kJitCompileKey(uint root, V2TraceTier tier, M68kJitCompileKind kind)
            {
                Root = root;
                Tier = tier;
                Kind = kind;
            }

            public uint Root { get; }

            public V2TraceTier Tier { get; }

            public M68kJitCompileKind Kind { get; }

            public bool Equals(M68kJitCompileKey other)
                => Root == other.Root && Tier == other.Tier && Kind == other.Kind;

            public override bool Equals(object? obj)
                => obj is M68kJitCompileKey other && Equals(other);

            public override int GetHashCode()
                => HashCode.Combine(Root, Tier, Kind);
        }

        private readonly struct M68kTraceCompilationPlan
        {
            public M68kTraceCompilationPlan(
                uint root,
                V2TraceTier requestedTier,
                M68kJitCompileReason reason,
                uint codeStart,
                int byteLength,
                uint startGeneration,
                uint endGeneration,
                ushort[] codeWords,
                M68kDecodedInstruction[] traceInstructions,
                bool pureCpuBatchEligible,
                int[] instructionKindPrefixes,
                V2TracePlan v2Trace,
                M68kTraceDelegatePolicy delegatePolicy,
                bool v2BusGraphEnabled,
                bool m68000MemoryHelpers,
                bool m68040TranslationChecksEnabled,
                bool m68040DirectRamEnabled,
                bool guardCodeWrites,
                bool minimalCycleTiming,
                uint m68040MmuGeneration)
            {
                Root = root;
                RequestedTier = requestedTier;
                Reason = reason;
                CodeStart = codeStart;
                ByteLength = byteLength;
                StartGeneration = startGeneration;
                EndGeneration = endGeneration;
                CodeWords = codeWords;
                TraceInstructions = traceInstructions;
                PureCpuBatchEligible = pureCpuBatchEligible;
                InstructionKindPrefixes = instructionKindPrefixes;
                V2Trace = v2Trace;
                DelegatePolicy = delegatePolicy;
                V2BusGraphEnabled = v2BusGraphEnabled;
                M68000MemoryHelpers = m68000MemoryHelpers;
                M68040TranslationChecksEnabled = m68040TranslationChecksEnabled;
                M68040DirectRamEnabled = m68040DirectRamEnabled;
                GuardCodeWrites = guardCodeWrites;
                MinimalCycleTiming = minimalCycleTiming;
                M68040MmuGeneration = m68040MmuGeneration;
            }

            public uint Root { get; }

            public V2TraceTier RequestedTier { get; }

            public M68kJitCompileReason Reason { get; }

            public uint CodeStart { get; }

            public int ByteLength { get; }

            public uint StartGeneration { get; }

            public uint EndGeneration { get; }

            public ushort[] CodeWords { get; }

            public M68kDecodedInstruction[] TraceInstructions { get; }

            public bool PureCpuBatchEligible { get; }

            public int[] InstructionKindPrefixes { get; }

            public V2TracePlan V2Trace { get; }

            public M68kTraceDelegatePolicy DelegatePolicy { get; }

            public bool V2BusGraphEnabled { get; }

            public bool M68000MemoryHelpers { get; }

            public bool M68040TranslationChecksEnabled { get; }

            public bool M68040DirectRamEnabled { get; }

            public bool GuardCodeWrites { get; }

            public bool MinimalCycleTiming { get; }

            public uint M68040MmuGeneration { get; }
        }

        private readonly struct M68kTraceCompilationOptions
        {
            public M68kTraceCompilationOptions(
                bool v2Enabled,
                bool v2Tier3Enabled,
                bool v2MemoryReadEnabled,
                bool v2BusAccessEnabled,
                bool v2FastReadEnabled,
                bool v2BusGraphEnabled,
                bool workerGraphExpansionEnabled,
                bool m68040TranslationChecksEnabled,
                bool m68040DirectRamEnabled,
                bool guardCodeWrites,
                bool minimalCycleTiming,
                M68kJitCpuModel cpuModel,
                uint m68040MmuGeneration)
            {
                V2Enabled = v2Enabled;
                V2Tier3Enabled = v2Tier3Enabled;
                V2MemoryReadEnabled = v2MemoryReadEnabled;
                V2BusAccessEnabled = v2BusAccessEnabled;
                V2FastReadEnabled = v2FastReadEnabled;
                V2BusGraphEnabled = v2BusGraphEnabled;
                WorkerGraphExpansionEnabled = workerGraphExpansionEnabled;
                M68040TranslationChecksEnabled = m68040TranslationChecksEnabled;
                M68040DirectRamEnabled = m68040DirectRamEnabled;
                GuardCodeWrites = guardCodeWrites;
                MinimalCycleTiming = minimalCycleTiming;
                CpuModel = cpuModel;
                M68040MmuGeneration = m68040MmuGeneration;
            }

            public bool V2Enabled { get; }

            public bool V2Tier3Enabled { get; }

            public bool V2MemoryReadEnabled { get; }

            public bool V2BusAccessEnabled { get; }

            public bool V2FastReadEnabled { get; }

            public bool V2BusGraphEnabled { get; }

            public bool WorkerGraphExpansionEnabled { get; }

            public bool M68040TranslationChecksEnabled { get; }

            public bool M68040DirectRamEnabled { get; }

            public bool GuardCodeWrites { get; }

            public bool MinimalCycleTiming { get; }

            public M68kJitCpuModel CpuModel { get; }

            public uint M68040MmuGeneration { get; }
        }

        private readonly struct M68kTraceCompilationInput
        {
            public M68kTraceCompilationInput(
                uint root,
                V2TraceTier tier,
                M68kJitCompileReason reason,
                M68kJitCodeSnapshot snapshot,
                M68kTraceCompilationOptions options)
            {
                Root = root;
                Tier = tier;
                Reason = reason;
                Snapshot = snapshot;
                Options = options;
            }

            public uint Root { get; }

            public V2TraceTier Tier { get; }

            public M68kJitCompileReason Reason { get; }

            public M68kJitCodeSnapshot Snapshot { get; }

            public M68kTraceCompilationOptions Options { get; }
        }

        private readonly struct M68kV2PromotionCompilationInput
        {
            public M68kV2PromotionCompilationInput(
                uint root,
                V2TraceTier tier,
                uint currentCodeStart,
                int currentByteLength,
                M68kJitCodeSnapshot snapshot,
                M68kTraceCompilationOptions options,
                FastRamFusionEdge? fusionEdge = null)
            {
                Root = root;
                Tier = tier;
                CurrentCodeStart = currentCodeStart;
                CurrentByteLength = currentByteLength;
                Snapshot = snapshot;
                Options = options;
                FusionEdge = fusionEdge;
            }

            public FastRamFusionEdge? FusionEdge { get; }
            public uint Root { get; }

            public V2TraceTier Tier { get; }

            public uint CurrentCodeStart { get; }

            public int CurrentByteLength { get; }

            public M68kJitCodeSnapshot Snapshot { get; }

            public M68kTraceCompilationOptions Options { get; }
        }

        private readonly struct M68kV2PromotionCompilationPlan
        {
            public M68kV2PromotionCompilationPlan(
                uint root,
                V2TraceTier tier,
                uint codeStart,
                int byteLength,
                uint startGeneration,
                uint endGeneration,
                ushort[] codeWords,
                V2TracePlan v2Trace,
                bool v2BusGraphEnabled,
                bool m68000MemoryHelpers,
                bool m68040TranslationChecksEnabled,
                bool m68040DirectRamEnabled,
                bool guardCodeWrites,
                bool minimalCycleTiming,
                uint m68040MmuGeneration)
            {
                Root = root;
                Tier = tier;
                CodeStart = codeStart;
                ByteLength = byteLength;
                StartGeneration = startGeneration;
                EndGeneration = endGeneration;
                CodeWords = codeWords;
                V2Trace = v2Trace;
                V2BusGraphEnabled = v2BusGraphEnabled;
                M68000MemoryHelpers = m68000MemoryHelpers;
                M68040TranslationChecksEnabled = m68040TranslationChecksEnabled;
                M68040DirectRamEnabled = m68040DirectRamEnabled;
                GuardCodeWrites = guardCodeWrites;
                MinimalCycleTiming = minimalCycleTiming;
                M68040MmuGeneration = m68040MmuGeneration;
            }

            public uint Root { get; }

            public V2TraceTier Tier { get; }

            public uint CodeStart { get; }

            public int ByteLength { get; }

            public uint StartGeneration { get; }

            public uint EndGeneration { get; }

            public ushort[] CodeWords { get; }

            public V2TracePlan V2Trace { get; }

            public bool V2BusGraphEnabled { get; }

            public bool M68000MemoryHelpers { get; }

            public bool M68040TranslationChecksEnabled { get; }

            public bool M68040DirectRamEnabled { get; }

            public bool GuardCodeWrites { get; }

            public bool MinimalCycleTiming { get; }

            public uint M68040MmuGeneration { get; }
        }

        private readonly struct M68kTraceCompileSuccess
        {
            public M68kTraceCompileSuccess(M68kTraceCompilationPlan plan, TraceEntry trace)
            {
                Plan = plan;
                Trace = trace;
            }

            public M68kTraceCompilationPlan Plan { get; }

            public TraceEntry Trace { get; }
        }

        private readonly struct M68kPromotionCompileSuccess
        {
            public M68kPromotionCompileSuccess(M68kV2PromotionCompilationPlan plan, V2TraceCompilation compiled)
            {
                Plan = plan;
                Compiled = compiled;
            }

            public M68kV2PromotionCompilationPlan Plan { get; }

            public V2TraceCompilation Compiled { get; }
        }

        private readonly struct M68kJitCompileRequest
        {
            private M68kJitCompileRequest(
                int epoch,
                int priority,
                bool branchPressurePromotion,
                M68kJitCompileKind kind,
                M68kJitCompileKey key,
                M68kTraceCompilationInput trace,
                M68kV2PromotionCompilationInput promotion)
            {
                Epoch = epoch;
                Priority = priority;
                BranchPressurePromotion = branchPressurePromotion;
                Kind = kind;
                Key = key;
                Trace = trace;
                Promotion = promotion;
            }

            public static M68kJitCompileRequest ForTrace(
                int epoch,
                int priority,
                bool branchPressurePromotion,
                M68kTraceCompilationInput trace)
                => new M68kJitCompileRequest(
                    epoch,
                    priority,
                    branchPressurePromotion,
                    M68kJitCompileKind.Trace,
                    new M68kJitCompileKey(trace.Root, trace.Tier, M68kJitCompileKind.Trace),
                    trace,
                    default);

            public static M68kJitCompileRequest ForPromotion(
                int epoch,
                int priority,
                bool branchPressurePromotion,
                M68kV2PromotionCompilationInput promotion)
                => new M68kJitCompileRequest(
                    epoch,
                    priority,
                    branchPressurePromotion,
                    M68kJitCompileKind.Promotion,
                    new M68kJitCompileKey(promotion.Root, promotion.Tier, promotion.FusionEdge.HasValue
                        ? M68kJitCompileKind.FastRamFusion : M68kJitCompileKind.Promotion),
                    default,
                    promotion);

            public long Sequence { get; init; }

            public int Epoch { get; }

            public int Priority { get; private init; }

            public bool BranchPressurePromotion { get; }

            public M68kJitCompileKind Kind { get; }

            public M68kJitCompileKey Key { get; }

            public M68kTraceCompilationInput Trace { get; }

            public M68kV2PromotionCompilationInput Promotion { get; }

            public M68kJitCompileRequest WithPriority(int priority)
                => this with { Priority = priority };

            public M68kJitCompileResult Compile()
            {
                var stopwatch = Stopwatch.StartNew();
                var allocationStart = GC.GetAllocatedBytesForCurrentThread();
                try
                {
                    if (Kind == M68kJitCompileKind.Trace)
                    {
                        if (!TryCreateTraceCompilationPlanFromSnapshot(Trace, out var plan))
                        {
                            return M68kJitCompileResult.Failed(Epoch, BranchPressurePromotion, stopwatch, GetCompileAllocatedBytes(allocationStart), Key, Trace.Reason);
                        }

                        var trace = CompileTraceFromPlan(plan);
                        PrepareTraceEntry(trace);
                        return M68kJitCompileResult.ForTrace(
                            Epoch,
                            BranchPressurePromotion,
                            stopwatch,
                            GetCompileAllocatedBytes(allocationStart),
                            new M68kTraceCompileSuccess(plan, trace));
                    }

                    if (!TryCreateV2PromotionCompilationPlanFromSnapshot(Promotion, out var promotionPlan))
                    {
                        return M68kJitCompileResult.Failed(Epoch, BranchPressurePromotion, stopwatch, GetCompileAllocatedBytes(allocationStart), Key, M68kJitCompileReason.Promotion);
                    }

                    var compiled = CompileV2FromPlan(
                        promotionPlan.Root,
                        promotionPlan.V2Trace,
                        promotionPlan.V2BusGraphEnabled,
                        promotionPlan.M68000MemoryHelpers,
                        promotionPlan.M68040TranslationChecksEnabled,
                        promotionPlan.M68040DirectRamEnabled,
                        promotionPlan.GuardCodeWrites,
                        promotionPlan.MinimalCycleTiming,
                        fastRamFusion: Key.Kind == M68kJitCompileKind.FastRamFusion);
                    PrepareCompiledTrace(compiled.Compiled!);
                    return M68kJitCompileResult.ForPromotion(
                        Epoch,
                        BranchPressurePromotion,
                        Key,
                        stopwatch,
                        GetCompileAllocatedBytes(allocationStart),
                        new M68kPromotionCompileSuccess(
                            promotionPlan,
                            compiled));
                }
                catch
                {
                    var reason = Kind == M68kJitCompileKind.Trace ? Trace.Reason : M68kJitCompileReason.Promotion;
                    return M68kJitCompileResult.Failed(Epoch, BranchPressurePromotion, stopwatch, GetCompileAllocatedBytes(allocationStart), Key, reason);
                }
            }

            private static long GetCompileAllocatedBytes(long allocationStart)
                => Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocationStart);
        }

        private readonly struct M68kJitCompileResult
        {
            private M68kJitCompileResult(
                int epoch,
                bool branchPressurePromotion,
                bool succeeded,
                long compileMilliseconds,
                long compileAllocatedBytes,
                M68kJitCompileKey key,
                M68kJitCompileReason reason,
                M68kTraceCompileSuccess? trace,
                M68kPromotionCompileSuccess? promotion)
            {
                Epoch = epoch;
                BranchPressurePromotion = branchPressurePromotion;
                Succeeded = succeeded;
                CompileMilliseconds = compileMilliseconds;
                CompileAllocatedBytes = compileAllocatedBytes;
                Key = key;
                Reason = reason;
                Trace = trace;
                Promotion = promotion;
            }

            public static M68kJitCompileResult ForTrace(
                int epoch,
                bool branchPressurePromotion,
                Stopwatch stopwatch,
                long compileAllocatedBytes,
                M68kTraceCompileSuccess trace)
                => new M68kJitCompileResult(
                    epoch,
                    branchPressurePromotion,
                    succeeded: true,
                    stopwatch.ElapsedMilliseconds,
                    compileAllocatedBytes,
                    new M68kJitCompileKey(trace.Plan.Root, trace.Plan.RequestedTier, M68kJitCompileKind.Trace),
                    trace.Plan.Reason,
                    trace,
                    null);

            public static M68kJitCompileResult ForPromotion(
                int epoch,
                bool branchPressurePromotion,
                M68kJitCompileKey key,
                Stopwatch stopwatch,
                long compileAllocatedBytes,
                M68kPromotionCompileSuccess promotion)
                => new M68kJitCompileResult(
                    epoch,
                    branchPressurePromotion,
                    succeeded: true,
                    stopwatch.ElapsedMilliseconds,
                    compileAllocatedBytes,
                    key,
                    M68kJitCompileReason.Promotion,
                    null,
                    promotion);

            public static M68kJitCompileResult Failed(
                int epoch,
                bool branchPressurePromotion,
                Stopwatch stopwatch,
                long compileAllocatedBytes,
                M68kJitCompileKey key,
                M68kJitCompileReason reason)
                => new M68kJitCompileResult(
                    epoch,
                    branchPressurePromotion,
                    succeeded: false,
                    stopwatch.ElapsedMilliseconds,
                    compileAllocatedBytes,
                    key,
                    reason,
                    null,
                    null);

            public int Epoch { get; }

            public bool BranchPressurePromotion { get; }

            public bool Succeeded { get; }

            public long CompileMilliseconds { get; }

            public long CompileAllocatedBytes { get; }

            public M68kJitCompileKey Key { get; }

            public M68kJitCompileReason Reason { get; }

            public M68kTraceCompileSuccess? Trace { get; }

            public M68kPromotionCompileSuccess? Promotion { get; }
        }

        private sealed class M68kAsyncJitCompiler : IDisposable
        {
            private readonly object _gate = new object();
            private readonly int _capacity;
            private readonly Dictionary<M68kJitCompileKey, M68kJitCompileRequest> _pending = new();
            private readonly SortedList<(int Priority, long Sequence), M68kJitCompileKey> _pendingByPriority = new();
            private readonly HashSet<M68kJitCompileKey> _compiling = new HashSet<M68kJitCompileKey>();
            private readonly ConcurrentQueue<M68kJitCompileResult> _completed = new ConcurrentQueue<M68kJitCompileResult>();
            private readonly Queue<Task> _fastRamLoops = new();
            private readonly Thread[] _workers;
            private bool _stopping;
            private int _compilingFastRamLoops;
            private long _nextSequence;
            private int _maxQueueDepth;

            public M68kAsyncJitCompiler(int workerCount, int capacity)
            {
                _capacity = Math.Max(1, capacity);
                _workers = new Thread[Math.Max(1, workerCount)];
                for (var i = 0; i < _workers.Length; i++)
                {
                    var worker = new Thread(WorkerLoop)
                    {
                        IsBackground = true,
                        Name = "M68k async JIT compiler " + i
                    };
                    _workers[i] = worker;
                    worker.Start();
                }
            }

            public bool TryEnqueueFastRamLoop(Task compilation)
            {
                // Starting the CLR thread pool here can block the emulation owner.
                // Retry a contended handoff on the next visit to this loop.
                if (!Monitor.TryEnter(_gate))
                    return false;
                try
                {
                    if (_stopping)
                        return false;
                    _fastRamLoops.Enqueue(compilation);
                    Monitor.Pulse(_gate);
                    return true;
                }
                finally
                {
                    Monitor.Exit(_gate);
                }
            }

            public M68kAsyncJitQueueResult Enqueue(M68kJitCompileRequest request, out int queueDepth)
            {
                lock (_gate)
                {
                    queueDepth = _pending.Count;
                    if (_stopping)
                    {
                        return M68kAsyncJitQueueResult.Dropped;
                    }

                    if (_compiling.Contains(request.Key))
                    {
                        return M68kAsyncJitQueueResult.DedupedCompiling;
                    }

                    if (TryUpdatePendingPriority(request.Key, request.Priority))
                        return M68kAsyncJitQueueResult.DedupedPending;

                    if (_pending.Count >= _capacity)
                    {
                        if (request.Priority <= _pendingByPriority.GetKeyAtIndex(0).Priority)
                            return M68kAsyncJitQueueResult.Dropped;

                        RemovePendingAt(0, out _);
                    }

                    request = request with { Sequence = ++_nextSequence };
                    _pending.Add(request.Key, request);
                    _pendingByPriority.Add((request.Priority, request.Sequence), request.Key);
                    queueDepth = _pending.Count;
                    if (queueDepth > _maxQueueDepth)
                    {
                        _maxQueueDepth = queueDepth;
                    }

                    Monitor.Pulse(_gate);
                    return M68kAsyncJitQueueResult.Queued;
                }
            }

            public bool TryResolveWithoutSnapshot(
                M68kJitCompileKey key,
                int priority,
                out M68kAsyncJitQueueResult result,
                out int queueDepth)
            {
                lock (_gate)
                {
                    queueDepth = _pending.Count;
                    result = M68kAsyncJitQueueResult.Dropped;
                    if (_stopping)
                    {
                        return false;
                    }

                    if (_compiling.Contains(key))
                    {
                        result = M68kAsyncJitQueueResult.DedupedCompiling;
                        return true;
                    }

                    if (TryUpdatePendingPriority(key, priority))
                    {
                        result = M68kAsyncJitQueueResult.DedupedPending;
                        return true;
                    }

                    return queueDepth >= _capacity &&
                        priority <= _pendingByPriority.GetKeyAtIndex(0).Priority;
                }
            }

            private bool TryUpdatePendingPriority(M68kJitCompileKey key, int priority)
            {
                ref var pending = ref CollectionsMarshal.GetValueRefOrNullRef(_pending, key);
                if (Unsafe.IsNullRef(ref pending))
                    return false;
                if (priority > pending.Priority)
                {
                    _pendingByPriority.Remove((pending.Priority, pending.Sequence));
                    _pendingByPriority.Add((priority, pending.Sequence), key);
                    pending = pending.WithPriority(priority);
                }
                return true;
            }

            private void RemovePendingAt(int index, out M68kJitCompileRequest request)
            {
                var key = _pendingByPriority.GetValueAtIndex(index);
                _pendingByPriority.RemoveAt(index);
                _pending.Remove(key, out request);
            }

            private int FindOldestHighestPriority()
            {
                // The last rank gives the highest priority. Find the first
                // request with that priority to preserve FIFO ties.
                var first = 0;
                var last = _pendingByPriority.Count - 1;
                var priority = _pendingByPriority.GetKeyAtIndex(last).Priority;
                while (first < last)
                {
                    var middle = first + (last - first) / 2;
                    if (_pendingByPriority.GetKeyAtIndex(middle).Priority < priority)
                        first = middle + 1;
                    else
                        last = middle;
                }
                return first;
            }

            public bool TryDequeueCompleted(out M68kJitCompileResult result)
                => _completed.TryDequeue(out result);

            public void Clear()
            {
                lock (_gate)
                {
                    _pending.Clear();
                    _pendingByPriority.Clear();
                    _fastRamLoops.Clear();
                    Monitor.PulseAll(_gate);
                }

                while (_completed.TryDequeue(out _))
                {
                }
            }

            public int MaxQueueDepth => Volatile.Read(ref _maxQueueDepth);

            public bool IsIdle
            {
                get
                {
                    lock (_gate)
                    {
                        return _pending.Count == 0 && _compiling.Count == 0 && _completed.IsEmpty &&
                            _fastRamLoops.Count == 0 && _compilingFastRamLoops == 0;
                    }
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    _stopping = true;
                    _pending.Clear();
                    _pendingByPriority.Clear();
                    _fastRamLoops.Clear();
                    Monitor.PulseAll(_gate);
                }

                for (var i = 0; i < _workers.Length; i++)
                {
                    var worker = _workers[i];
                    if (worker.IsAlive)
                    {
                        worker.Join(TimeSpan.FromSeconds(1));
                    }
                }

                while (_completed.TryDequeue(out _))
                {
                }
            }

            private void WorkerLoop()
            {
                while (true)
                {
                    M68kJitCompileRequest request = default;
                    Task? fastRamLoop;
                    lock (_gate)
                    {
                        while (_pending.Count == 0 && _fastRamLoops.Count == 0 && !_stopping)
                        {
                            Monitor.Wait(_gate);
                        }

                        if (_stopping)
                        {
                            return;
                        }

                        if (_fastRamLoops.TryDequeue(out fastRamLoop))
                        {
                            _compilingFastRamLoops++;
                        }
                        else
                        {
                            RemovePendingAt(FindOldestHighestPriority(), out request);
                            _compiling.Add(request.Key);
                        }
                    }

                    if (fastRamLoop != null)
                    {
                        fastRamLoop.RunSynchronously(TaskScheduler.Default);
                        lock (_gate)
                        {
                            _compilingFastRamLoops--;
                        }
                        continue;
                    }

                    var result = request.Compile();
                    lock (_gate)
                    {
                        _compiling.Remove(request.Key);
                        if (!_stopping)
                        {
                            _completed.Enqueue(result);
                        }
                    }
                }
            }
        }

        private readonly struct V2HandoffBlockCacheEntry
        {
            public V2HandoffBlockCacheEntry(string reason, uint targetGeneration)
            {
                Reason = reason;
                TargetGeneration = targetGeneration;
            }

            public string Reason { get; }

            public uint TargetGeneration { get; }
        }

        private enum M68000V2PipelineMode : byte { Discard, Classic, Preserve }

        private sealed class TraceEntry
        {
            public static readonly TraceEntry Empty = new(0, 0, 0, 0, 0, [], [], null, false, null, null,
                V2TraceTier.None, 0, false, false, M68000V2PipelineMode.Discard, false, 0);

            public TraceEntry(
                uint root,
                uint codeStart,
                int byteLength,
                uint startGeneration,
                uint endGeneration,
                ushort[] codeWords,
                int[] instructionKindPrefixes,
                CompiledTrace? compiled,
                bool pureCpuBatchEligible,
                CompiledTrace? pureCompiled,
                CompiledTrace? v2Compiled,
                V2TraceTier v2Tier,
                int v2InstructionCount,
                bool v2HasInternalLoop,
                bool v2PureCpuBatchEligible,
                M68000V2PipelineMode m68000V2Pipeline,
                bool m68040TranslationChecksEnabled,
                uint m68040MmuGeneration,
                bool hasFastRamFusionEntries = false)
            {
                Root = root;
                CodeStart = codeStart;
                ByteLength = byteLength;
                StartGeneration = startGeneration;
                EndGeneration = endGeneration;
                CodeWords = codeWords;
                InstructionKindPrefixes = instructionKindPrefixes;
                HasFastRamFusionEntries = hasFastRamFusionEntries;
                Compiled = compiled;
                PureCpuBatchEligible = pureCpuBatchEligible;
                PureCompiled = pureCompiled;
                V2Compiled = v2Compiled;
                V2Tier = v2Tier;
                V2InstructionCount = v2InstructionCount;
                V2HasInternalLoop = v2HasInternalLoop;
                V2PureCpuBatchEligible = v2PureCpuBatchEligible;
                M68000V2Pipeline = m68000V2Pipeline;
                M68040TranslationChecksEnabled = m68040TranslationChecksEnabled;
                M68040MmuGeneration = m68040MmuGeneration;
            }

            public uint Root { get; }

            public uint CodeStart { get; }

            public int ByteLength { get; }

            public uint StartGeneration { get; }

            public uint EndGeneration { get; }

            public ushort[] CodeWords { get; }

            public int[] InstructionKindPrefixes { get; }

            public CompiledTrace? Compiled { get; }

            public bool PureCpuBatchEligible { get; }

            public CompiledTrace? PureCompiled { get; }

            public CompiledTrace? V2Compiled { get; }

            public bool HasFastRamFusionEntries { get; }
            public V2TraceTier V2Tier { get; }

            public int V2InstructionCount { get; }

            public bool V2HasInternalLoop { get; }

            public bool V2PureCpuBatchEligible { get; }

            public M68000V2PipelineMode M68000V2Pipeline { get; }

            public bool M68040TranslationChecksEnabled { get; }

            public uint M68040MmuGeneration { get; }

            public TraceEntry WithGenerations(uint startGeneration, uint endGeneration)
                => new TraceEntry(
                    Root,
                    CodeStart,
                    ByteLength,
                    startGeneration,
                    endGeneration,
                    CodeWords,
                    InstructionKindPrefixes,
                    Compiled,
                    PureCpuBatchEligible,
                    PureCompiled,
                    V2Compiled,
                    V2Tier,
                    V2InstructionCount,
                    V2HasInternalLoop,
                    V2PureCpuBatchEligible,
                    M68000V2Pipeline,
                    M68040TranslationChecksEnabled,
                    M68040MmuGeneration,
                    HasFastRamFusionEntries);

            public TraceEntry WithV2(
                uint codeStart,
                int byteLength,
                uint startGeneration,
                uint endGeneration,
                ushort[] codeWords,
                CompiledTrace compiled,
                V2TraceTier tier,
                int instructionCount,
                bool hasInternalLoop,
                bool pureCpuBatchEligible,
                M68000V2PipelineMode m68000V2Pipeline,
                bool hasFastRamFusionEntries = false)
                => new TraceEntry(
                    Root,
                    codeStart,
                    byteLength,
                    startGeneration,
                    endGeneration,
                    codeWords,
                    InstructionKindPrefixes,
                    Compiled,
                    PureCpuBatchEligible,
                    PureCompiled,
                    compiled,
                    tier,
                    instructionCount,
                    hasInternalLoop,
                    pureCpuBatchEligible,
                    m68000V2Pipeline,
                    M68040TranslationChecksEnabled,
                    M68040MmuGeneration,
                    hasFastRamFusionEntries);
        }

        private sealed class NoOpBoundary : IM68kInstructionBoundary
        {
            public static NoOpBoundary Instance { get; } = new NoOpBoundary();

            public bool BeforeInstruction()
            {
                return true;
            }

            public void AfterInstruction(long previousCycle, long currentCycle)
            {
                _ = previousCycle;
                _ = currentCycle;
            }
        }
    }

    internal struct M68kJitCounters
    {
        public long TraceHits { get; set; }

        public long V2TraceHits { get; set; }

        public long V2RejectedCandidates { get; set; }

        public long V2RejectedChipRam { get; set; }

        public long V2RejectedHostTrap { get; set; }

        public long V2RejectedDecode { get; set; }

        public long V2RejectedUnsupportedOperation { get; set; }

        public long V2RejectedUnsupportedEa { get; set; }

        public long V2RejectedBudget { get; set; }

        public long V2RejectedEmpty { get; set; }

        public long V2DisabledGraphHoleRoots { get; set; }

        public long V2DisabledBranchExitRoots { get; set; }

        public long V2BranchPressureLimitedRoots { get; set; }

        public long V2DisabledEntryMismatchRoots { get; set; }

        public long V2GraphHoleTargetCompiles { get; set; }

        public long V2TraceHandoffAttempts { get; set; }

        public long V2TraceHandoffExecutions { get; set; }

        public long V2TraceHandoffInstructions { get; set; }

        public long V2TraceHandoffFailures { get; set; }

        public long V2TraceHandoffQueuedNotReady { get; set; }

        public long V2TraceHandoffCacheHits { get; set; }

        public long V2TraceHandoffCacheStores { get; set; }

        public long V2TraceHandoffNoCycleSlack { get; set; }

        public long V2BusAccessBatchExecutions { get; set; }

        public long V2BusAccessBatchInstructions { get; set; }

        public long V2BoundLapInstructions { get; set; }

        public long V2BoundLapBatches { get; set; }

        public long V2BusAccessBatchBoundaryCallsSaved { get; set; }

        public string? V2BusAccessBatchLengthHistogram { get; set; }

        public string? V2BusAccessBatchWakeSourceTop { get; set; }

        public string? V2UnsupportedOperationTop { get; set; }

        public string? V2UnsupportedEaTop { get; set; }

        public string? V2GraphHoleTop { get; set; }

        public string? V2TraceHandoffBlockTop { get; set; }

        public string? V2TraceHandoffFailureTop { get; set; }

        public string? V2BranchPressureLimitTop { get; set; }

        public string? V2BranchPressureTargetStateTop { get; set; }

        public long V2Tier0CompiledTraces { get; set; }

        public long V2Tier1CompiledTraces { get; set; }

        public long V2Tier2CompiledTraces { get; set; }

        public long V2Tier3CompiledTraces { get; set; }

        public long V2TierPromotions { get; set; }

        public long V2TierPressurePromotions { get; set; }

        public long V2WorkerExpandedGraphs { get; set; }

        public long V2WorkerExpandedGraphInstructions { get; set; }

        public long V2WorkerExpandedGraphBytes { get; set; }

        public long AsyncRequestsQueued { get; set; }

        public long AsyncRequestsDeduped { get; set; }

        public long AsyncRequestsDropped { get; set; }

        public long AsyncPriorityBumps { get; set; }

        public long AsyncSnapshotCapturesAvoided { get; set; }

        public long AsyncWorkerCompilesStarted { get; set; }

        public long AsyncWorkerCompilesCompleted { get; set; }

        public long AsyncWorkerCompilesFailed { get; set; }

        public long AsyncCompletedInstalled { get; set; }

        public long AsyncCompletedDiscardedStale { get; set; }

        public long AsyncCompletedDiscardedSuperseded { get; set; }

        public long AsyncTier0Installs { get; set; }

        public long AsyncTier1Installs { get; set; }

        public long AsyncTier2Installs { get; set; }

        public long AsyncTier3Installs { get; set; }

        public long AsyncMaxQueueDepth { get; set; }

        public long AsyncWorkerCompileMilliseconds { get; set; }

        public long AsyncWorkerCompileAllocatedBytes { get; set; }

        public long CompiledTraces { get; set; }

        public long ClassicTraceMethodsCompiled { get; set; }

        public long PureClassicTraceMethodsCompiled { get; set; }

        public long V2TraceMethodsCompiled { get; set; }

        public long SynchronousCompileMilliseconds { get; set; }

        public long SynchronousCompileAllocatedBytes { get; set; }

        public long SideExits { get; set; }

        public long V2SideExits { get; set; }

        public long V2SideExitEntryMismatch { get; set; }

        public long V2SideExitOutOfBlockBranch { get; set; }

        public long V2SideExitBeforeGraph { get; set; }

        public long V2SideExitBeyondGraph { get; set; }

        public long V2SideExitChipRam { get; set; }

        public long V2SideExitHostTrap { get; set; }

        public long V2SideExitGraphHole { get; set; }

        public long V2SideExitConditionalFallthrough { get; set; }

        public long V2LazyWritebacks { get; set; }

        public long V2FlagMaterializations { get; set; }

        public long V2BranchPendingFlagChecks { get; set; }

        public long V2BranchStatusFlagChecks { get; set; }

        public long V2ZeroWaitReadRealFast { get; set; }

        public long V2ZeroWaitReadRom { get; set; }

        public long V2ZeroWaitReadOverlay { get; set; }

        public long V2ZeroWaitWriteRealFast { get; set; }

        public long V2ZeroWaitReadSlow { get; set; }

        public long V2ZeroWaitWriteSlow { get; set; }

        public long M68040DirectPseudoFastReads { get; set; }

        public long M68040DirectPseudoFastWrites { get; set; }

        public long M68040DirectRealFastReads { get; set; }

        public long M68040DirectRealFastWrites { get; set; }

        public long M68040DirectRamReadMisses { get; set; }

        public long M68040DirectRamWriteMisses { get; set; }

        public long M68040DirectPseudoFastTimingFlushes { get; set; }

        public long M68040DirectRamWriteCompletionFlushes { get; set; }

        public long M68040Move16DirectCopies { get; set; }

        public long M68040Move16Vector128Copies { get; set; }

        public long M68040Move16UInt64Copies { get; set; }

        public long M68040Move16UInt32Copies { get; set; }

        public long M68040Move16Fallbacks { get; set; }

        public long Invalidations { get; set; }

        public long FallbackInstructions { get; set; }

        public string? FallbackReasonTop { get; set; }

        public string? FallbackInstructionTop { get; set; }

        public string? FallbackRootTop { get; set; }

        public long NativeM68040FpuIlInstructions { get; set; }

        public long M68040FpuFallbackInstructions { get; set; }

        public long M68040NativeFpuConditionSites { get; set; }

        public long M68040FpuBsunSlowPathExits { get; set; }

        public long M68040FpuTrapSlowPathExits { get; set; }

        public long BlacklistCount { get; set; }

        public long UnsupportedOpcode { get; set; }

        public long UnsupportedEa { get; set; }

        public long HostTrapBailouts { get; set; }

        public long SystemInstructionBailouts { get; set; }

        public long ExceptionInstructionBailouts { get; set; }

        public long GenerationMismatches { get; set; }

        public long BoundarySideExits { get; set; }

        public long SelfModifiedCodeExits { get; set; }

        public long StoppedFastForwards { get; set; }

        public long StoppedFastForwardCycles { get; set; }

        public long DirectIlInstructions { get; set; }

        public long HelperIlInstructions { get; set; }

        public long GenerationGuardExits { get; set; }

        public long M68040MmuGenerationGuardExits { get; set; }

        public long PureTraceBatchExecutions { get; set; }

        public long PureTraceBatchInstructions { get; set; }

        public long PureTraceBatchBoundaryCallsSaved { get; set; }

        public long PureTraceBatchSideExits { get; set; }

        public string? PureTraceBatchLengthHistogram { get; set; }

        public string? PureTraceBatchWakeSourceTop { get; set; }

        public long DirectCpuIlInstructions { get; set; }

        public long DirectMemoryIlInstructions { get; set; }

        public long SpecializedHelperIlInstructions { get; set; }
    }
}
