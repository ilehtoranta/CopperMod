using System.Collections.Generic;
using System.Reflection.Emit;

namespace Copper68k
{
    internal sealed partial class M68kJitCore
    {
        private const int FastRamFusionHits = 64;
        private const int MaxFastRamFusionCandidates = 16;
        private const int MaxFastRamFusionInstructions = 32;
        private Dictionary<uint, (FastRamFusionEdge Edge, int Hits)>? _fastRamFusionCandidates;
        private TraceEntry? _fastRamFusionContinuation;
        private uint _fastRamFusionContinuationPc;

        private readonly record struct FastRamFusionEdge(uint Branch, uint Target);

        private void ObserveFastRamFusionEdge(TraceEntry source, uint target)
        {
            // The ordinary snapshot begins at the source and cannot see a
            // preceding block. Use one page so the existing guard covers both.
            if (_cpuModel != M68kJitCpuModel.M68040 || _asyncCompiler == null || _amigaBus == null ||
                InstructionCacheEnabled ||
                !State.M68040Mmu.DirectIdentityAccessEnabled ||
                !IsUncachedFastCode(target) || (State.LastOpcode & 0xFF00) != 0x6000 ||
                GetCodePageKey(target) != GetCodePageKey(source.CodeStart + (uint)source.ByteLength - 1))
                return;

            var edge = new FastRamFusionEdge(State.LastInstructionProgramCounter, target);
            var candidates = _fastRamFusionCandidates ??= new();
            if (!candidates.TryGetValue(source.Root, out var candidate))
            {
                if (candidates.Count < MaxFastRamFusionCandidates)
                    candidates.Add(source.Root, (edge, 1));
                return;
            }

            if (candidate.Hits >= FastRamFusionHits)
                return;
            var hits = candidate.Edge == edge ? candidate.Hits + 1 : 1;
            candidates[source.Root] = (edge, hits);
            if (hits != FastRamFusionHits ||
                !_amigaBus.TryCaptureJitCodeSnapshot(target,
                    CodeGenerationPageSize - (int)(target & (CodeGenerationPageSize - 1)), out var snapshot))
                return;

            // The worker decodes the wider snapshot and uses the existing V2
            // emitter. The emulation owner performs the ordinary install guards.
            var input = new M68kV2PromotionCompilationInput(source.Root, source.V2Tier,
                source.CodeStart, source.ByteLength, snapshot,
                CreateTraceCompilationOptions(source.Root, M68kJitCompileReason.Promotion), edge);
            var priority = CalculateAsyncCompilePriority(source.Root, source.V2Tier,
                M68kJitCompileReason.Promotion, hits, branchExits: 0, hasInternalLoop: false);
            var request = M68kJitCompileRequest.ForPromotion(_asyncCompileEpoch, priority,
                branchPressurePromotion: false, input);
            var result = _asyncCompiler.Enqueue(request, out _);
            RecordAsyncQueueResult(result);
            if (result == M68kAsyncJitQueueResult.Dropped)
                candidates[source.Root] = (edge, FastRamFusionHits / 2);
        }

        private bool CanInstallFastRamFusion(TraceEntry current, M68kV2PromotionCompilationPlan plan)
            => !InstructionCacheEnabled && State.M68040Mmu.DirectIdentityAccessEnabled &&
                current.V2PureCpuBatchEligible && current.V2Tier <= plan.Tier &&
                plan.CodeStart < current.CodeStart &&
                (ulong)plan.CodeStart + (uint)plan.ByteLength >= (ulong)current.CodeStart + (uint)current.ByteLength;

        private static void EmitFastRamFusionEntry(
            ILGenerator il, V2EmitContext context, uint root, Label[] labels,
            Dictionary<uint, int> addressToIndex, Label returnZero)
        {
            var pc = il.DeclareLocal(typeof(uint));
            context.EmitLoadProgramCounter();
            il.Emit(OpCodes.Stloc, pc);
            il.Emit(OpCodes.Ldloc, pc);
            EmitLoadUIntConstant(il, root);
            il.Emit(OpCodes.Beq, labels[addressToIndex[root]]);

            foreach (var (address, index) in addressToIndex)
            {
                if (address == root)
                    continue;
                il.Emit(OpCodes.Ldloc, pc);
                EmitLoadUIntConstant(il, address);
                il.Emit(OpCodes.Beq, labels[index]);
            }

            il.Emit(OpCodes.Br, returnZero);
        }

        private static bool IsFastRamFusionPlan(uint root, V2TracePlan plan, FastRamFusionEdge edge)
        {
            if (!plan.PureCpuBatchEligible || plan.InstructionCount > MaxFastRamFusionInstructions ||
                plan.CodeStart != edge.Target)
                return false;

            var branches = 0;
            var foundEdge = false;
            var foundReturn = false;
            foreach (var instruction in plan.Instructions)
            {
                if (instruction.Operation == M68kJitOperation.Bra)
                {
                    branches++;
                    var target = GetBranchTarget(instruction);
                    foundEdge |= instruction.ProgramCounter == edge.Branch && target == edge.Target;
                    foundReturn |= target == root;
                }
                else if (!IsV2RegisterRunInstruction(instruction))
                {
                    return false;
                }
            }

            return foundEdge && foundReturn && branches == 2;
        }
    }
}
