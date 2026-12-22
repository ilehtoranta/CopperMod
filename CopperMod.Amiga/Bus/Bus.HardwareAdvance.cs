/*
 * Copyright (C) 2026 Ilkka Lehtoranta
 * SPDX-License-Identifier: MIT
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace CopperMod.Amiga.Bus
{
    internal sealed partial class Bus
    {
        internal void AdvanceCausalBusCoreThrough(long targetCycle)
            => _hardwareScheduler.DrainSlotContendedAccessCore(targetCycle);

        internal void RequestHardwareInterrupt(ushort intreqBit, long cycle)
        {
            Paula.RequestInterrupt(intreqBit, Math.Max(0, cycle));
            _hardwareScheduler.NotifyWorkScheduled(cycle);
        }

        internal void NotifyHardwareWorkScheduled(long cycle)
            => _hardwareScheduler.NotifyWorkScheduled(cycle);

        internal void SynchronizeBlitterThrough(long targetCycle)
            => _hardwareScheduler.SynchronizeBlitterThrough(targetCycle);

        internal void SynchronizePaulaThrough(long targetCycle)
            => _hardwareScheduler.SynchronizePaulaThrough(targetCycle);

        internal void SynchronizeDiskThrough(long targetCycle)
            => _hardwareScheduler.SynchronizeDiskThrough(targetCycle);

        internal void SynchronizeLiveDisplayThrough(long targetCycle)
            => _hardwareScheduler.DrainTo(
                targetCycle,
                AmigaHardwareEventMask.Agnus | AmigaHardwareEventMask.ForceCatchUp);

        public void AdvanceRasterTo(long targetCycle)
            => _hardwareScheduler.DrainTo(
                targetCycle,
                AmigaHardwareEventMask.Raster | AmigaHardwareEventMask.ForceCatchUp);

        internal void AdvanceRasterCoreTo(long targetCycle)
        {
            targetCycle = Math.Max(0, targetCycle);
            if (targetCycle <= _lastRasterAdvanceCycle)
            {
                return;
            }

            _lastRasterAdvanceCycle = targetCycle;
            while (_nextHorizontalSyncCycle <= targetCycle)
            {
                CiaB.IncrementTod(_nextHorizontalSyncCycle, _pendingCiaInterrupts);
                _nextHorizontalSyncIndex++;
                _nextHorizontalSyncCycle = GetNextHorizontalSyncCycle(_nextHorizontalSyncCycle);
            }

            if (targetCycle < _nextVerticalBlankCycle)
            {
                return;
            }

            while (_nextVerticalBlankCycle <= targetCycle)
            {
                CiaA.IncrementTod(_nextVerticalBlankCycle, _pendingCiaInterrupts);
                if (_chipset == AmigaChipset.OcsPal)
                {
                    Paula.ScheduleVerticalBlankInterrupt(_nextVerticalBlankCycle);
                }
                else
                {
                    RequestHardwareInterrupt(AmigaConstants.IntreqVerticalBlank, _nextVerticalBlankCycle);
                }
                _nextVerticalBlankCycle = GetNextVerticalBlankCycle(_nextVerticalBlankCycle);
            }
        }

        private void UpdateBeamPosition(long targetCycle)
        {
            var beam = _beamClock.GetPosition(targetCycle);
            var horizontal = EncodeVhposrHorizontal(beam.BeamHorizontal, targetCycle);
            Paula.SetBeamPosition(beam.BeamLine, horizontal, beam.IsLongFrame);
        }

        private void ResetHorizontalSyncCounter()
        {
            _nextHorizontalSyncIndex = 1;
            _nextHorizontalSyncCycle = Math.Max(1, GetNextHorizontalSyncCycle(0));
        }

        private void RecalculateRasterEvents(long cycle)
        {
            var beam = _beamClock.GetPosition(cycle);
            var lineStart = _beamClock.GetLineStartCycle(cycle);
            var hsyncOffset = _agnusRegisters.VariableHSyncEnabled
                ? (long)_agnusRegisters.HSyncStart * _rasterTiming.CpuCyclesPerColorClock
                : _beamClock.GetLineCyclesAt(cycle);
            _nextHorizontalSyncCycle = lineStart + hsyncOffset;
            if (_nextHorizontalSyncCycle <= cycle)
                _nextHorizontalSyncCycle = GetNextHorizontalSyncCycle(cycle);
            _nextHorizontalSyncIndex = beam.BeamLine + 1;
            _nextVerticalBlankCycle = GetNextVerticalBlankCycle(cycle);
            _rasterlineScheduleCache.Reset();
        }

        private long GetNextVerticalBlankCycle(long cycle)
        {
            var beam = _beamClock.GetPosition(cycle);
            if (!_agnusRegisters.VariableVBlankEnabled && !_agnusRegisters.VariableVSyncEnabled)
                return _beamClock.GetNextFrameStartCycle(cycle);

            var line = _agnusRegisters.VariableVBlankEnabled
                ? _agnusRegisters.VBlankStart
                : _agnusRegisters.VSyncStart;
            var candidate = _beamClock.GetLineStartCycle(beam.FrameStartCycle, line);
            if (candidate <= cycle)
                candidate = _beamClock.GetLineStartCycle(_beamClock.GetNextFrameStartCycle(cycle), line);
            return candidate;
        }

        private long GetNextHorizontalSyncCycle(long cycle)
        {
            var nextLineStart = _beamClock.GetNextLineStartCycle(cycle);
            if (!_agnusRegisters.VariableHSyncEnabled)
            {
                return nextLineStart;
            }

            return nextLineStart +
                ((long)_agnusRegisters.HSyncStart * _rasterTiming.CpuCyclesPerColorClock);
        }

        internal AgnusBeamPosition GetBeamPosition(long cycle)
            => _beamClock.GetPosition(cycle);

        internal long GetFrameStopCycle(long frameStartCycle)
            => _beamClock.GetFrameStopCycle(frameStartCycle);

        internal long GetNextFrameStartCycle(long cycle)
            => _beamClock.GetNextFrameStartCycle(cycle);

        internal long GetLineStartCycle(long cycle)
            => _beamClock.GetLineStartCycle(cycle);

        internal long GetLineStartCycle(long frameStartCycle, int line)
            => _beamClock.GetLineStartCycle(frameStartCycle, line);

        internal long GetLineStopCycle(long cycle)
            => _beamClock.GetLineStopCycle(cycle);

        internal long GetNextLineStartCycle(long cycle)
            => _beamClock.GetNextLineStartCycle(cycle);

        internal int GetLineCyclesAt(long cycle)
            => _beamClock.GetLineCyclesAt(cycle);

        public void AdvanceCiasTo(long targetCycle)
            => _hardwareScheduler.DrainTo(
                targetCycle,
                AmigaHardwareEventMask.DiskEvents |
                    AmigaHardwareEventMask.CiaTimers |
                    AmigaHardwareEventMask.ForceCatchUp);

        public void AdvanceCiaTimersTo(long targetCycle)
            => _hardwareScheduler.DrainTo(
                targetCycle,
                AmigaHardwareEventMask.CiaTimers | AmigaHardwareEventMask.ForceCatchUp);

        public void AdvanceDmaTo(long targetCycle)
        {
            AdvanceDmaTo(targetCycle, advanceLiveAgnus: true, advancePassiveDiskInput: true);
        }

        public void AdvanceDmaTo(long targetCycle, bool advanceLiveAgnus)
        {
            AdvanceDmaTo(targetCycle, advanceLiveAgnus, advancePassiveDiskInput: true);
        }

        public void AdvanceDmaTo(long targetCycle, bool advanceLiveAgnus, bool advancePassiveDiskInput)
            => _hardwareScheduler.DrainTo(
                targetCycle,
                AmigaHardwareEventMask.PaulaRegister |
                    (_agnusLivePaulaEnabled
                        ? AmigaHardwareEventMask.PaulaDma
                        : AmigaHardwareEventMask.None) |
                    AmigaHardwareEventMask.DiskEvents |
                    (advancePassiveDiskInput ? AmigaHardwareEventMask.DiskPassiveInput : AmigaHardwareEventMask.None) |
                    (advanceLiveAgnus ? AmigaHardwareEventMask.Agnus : AmigaHardwareEventMask.None) |
                    AmigaHardwareEventMask.Blitter |
                    AmigaHardwareEventMask.ForceCatchUp);

        public void AdvanceHardwareTo(long targetCycle)
            => _hardwareScheduler.DrainTo(
                targetCycle,
                AmigaHardwareEventMask.All |
                    AmigaHardwareEventMask.DiskPassiveInput |
                    AmigaHardwareEventMask.ForceCatchUp);

        public void AdvanceHardwareEventsTo(long targetCycle)
            => _hardwareScheduler.DrainTo(
                targetCycle,
                AmigaHardwareEventMask.All | AmigaHardwareEventMask.CpuBoundary);

        public void AdvanceHardwareEventsTo(long targetCycle, int cpuInterruptMask)
        {
            var mask = (AmigaHardwareEventMask.All & ~AmigaHardwareEventMask.PaulaRegister) |
                AmigaHardwareEventMask.CpuBoundary;
            // Raster can schedule the following-CCK request latch during this
            // drain. Include its consumer before selecting a fixed event mask.
            if (Paula.HasCpuWakeWorkThrough(targetCycle, cpuInterruptMask) ||
                (_chipset == AmigaChipset.OcsPal && _nextVerticalBlankCycle <= targetCycle))
            {
                mask |= AmigaHardwareEventMask.PaulaRegister;
            }

            _hardwareScheduler.DrainTo(targetCycle, mask);
        }

        public long AdvanceStoppedCpuHardwareEventsTo(
            long currentCycle,
            long targetCycle,
            int cpuInterruptMask)
        {
            currentCycle = Math.Max(0, currentCycle);
            targetCycle = Math.Max(currentCycle, targetCycle);
            var reachedCycle = _hardwareScheduler.DrainSlotContendedUntilCpuInterrupt(
                targetCycle,
                cpuInterruptMask);
            AdvanceHardwareEventsTo(reachedCycle, cpuInterruptMask);
            return reachedCycle;
        }

        public AmigaHardwareSchedulerSnapshot CaptureHardwareSchedulerSnapshot()
            => _hardwareScheduler.CaptureSnapshot();

        internal void RecordCopperQuiescentCustomRegisterWrite(
            AmigaBusRequester requester,
            ushort offset,
            long cycle,
            HardwareScheduleImpact impact)
            => _hardwareScheduler.RecordCopperQuiescentCustomRegisterWrite(
                requester,
                offset,
                cycle,
                impact);

        public void SetHardwareSchedulerHostProfilingEnabled(bool enabled)
        {
            _hardwareScheduler.HostProfilingEnabled = enabled;
            _deferredCpuWaitDiagnosticsEnabled = enabled;
            Display.SetCpuWaitFixedSlotImageDiagnosticsEnabled(enabled);
            Display.SetHostProfilingEnabled(enabled);
            Blitter.SetAdvanceProfilingEnabled(enabled);
        }

        public void ResetHardwareSchedulerHostProfile()
        {
            _hardwareScheduler.ResetHostProfile();
            Display.ResetHostProfile();
            Blitter.ResetAdvanceProfileCounters();
        }

        internal void SetBlitterAdvanceMode(BlitterAdvanceMode mode)
            => Blitter.AdvanceMode = mode;

        internal void SetSlotScheduleAuditSink(Action<AgnusSlotScheduleAuditEntry>? sink)
            => _hrmSlotEngine.SetSlotScheduleAuditSink(sink);

        internal bool TryGetCommittedAgnusSlotOwner(long cycle, out AgnusChipSlotOwner owner)
            => _hrmSlotEngine.TryGetCommittedSlotOwner(cycle, out owner);

        internal bool IsCpuGrantAfterNiceBlitterWait(long cycle)
            => _hrmSlotEngine.IsCpuGrantAfterNiceBlitterWait(cycle);

        internal bool SlotScheduleAuditEnabled => _hrmSlotEngine.SlotScheduleAuditEnabled;

        internal AgnusSlotAuditSource PushSlotScheduleAuditSource(AgnusSlotAuditSource source)
        {
            var previous = _hrmSlotEngine.SlotScheduleAuditSource;
            _hrmSlotEngine.SlotScheduleAuditSource = source;
            return previous;
        }

        internal bool TryGetCommittedAgnusSlotSnapshot(
            long cycle,
            out AgnusChipSlotSnapshot snapshot)
            => _agnusBusExecutor.TryGetCommittedSlotSnapshot(cycle, out snapshot);

        internal void RestoreSlotScheduleAuditSource(AgnusSlotAuditSource source)
            => _hrmSlotEngine.SlotScheduleAuditSource = source;

        internal AgnusSlotAuditSourceState PushSlotScheduleAuditSource(
            AgnusSlotAuditSource source,
            int sourceA,
            int sourceB,
            int sourceC)
        {
            var previous = _hrmSlotEngine.SlotScheduleAuditSourceState;
            _hrmSlotEngine.SlotScheduleAuditSourceState = new AgnusSlotAuditSourceState(source, sourceA, sourceB, sourceC);
            return previous;
        }

        internal void RestoreSlotScheduleAuditSource(AgnusSlotAuditSourceState state)
            => _hrmSlotEngine.SlotScheduleAuditSourceState = state;

        internal bool TrySkipRasterlineScheduleDrain(
            long currentCycle,
            long targetCycle,
            AmigaHardwareEventMask mask)
            => _rasterlineScheduleCache.TrySkipDrain(currentCycle, targetCycle, mask);

        internal void InvalidateRasterlineSchedule(long cycle, AmigaHardwareEventMask mask)
            => _rasterlineScheduleCache.InvalidateFrom(cycle, mask);

        internal AmigaRasterlineScheduleCacheSnapshot CaptureRasterlineScheduleCacheSnapshot()
            => _rasterlineScheduleCache.CaptureSnapshot();

        internal void AdvanceCiaTimersCoreTo(long targetCycle)
        {
            CiaA.AdvanceTo(targetCycle, _pendingCiaInterrupts);
            CiaB.AdvanceTo(targetCycle, _pendingCiaInterrupts);
        }

        internal void AdvanceAgnusCoreTo(long targetCycle)
        {
            if (LiveAgnusDmaEnabled)
            {
                Agnus.AdvanceTo(targetCycle, Display.HasLiveDisplayWork());
            }
            else if (Display.NextAcceptedDisplayWordCycle <= targetCycle)
            {
                // Display DMA can run during CPU arbitration with the general Agnus clock disabled.
                Display.AdvanceLiveDmaTo(targetCycle);
            }
        }

        internal long GetNextRasterEventCycle(long currentCycle, long targetCycle)
        {
            if (targetCycle < currentCycle)
            {
                return long.MaxValue;
            }

            var next = Math.Min(_nextHorizontalSyncCycle, _nextVerticalBlankCycle);
            if (next > targetCycle)
            {
                return long.MaxValue;
            }

            return next <= currentCycle ? currentCycle : next;
        }

        internal long GetNextCiaTimerEventCycle(long currentCycle, long targetCycle)
        {
            var ciaA = CiaA.GetNextInterruptCycle(targetCycle);
            var ciaB = CiaB.GetNextInterruptCycle(targetCycle);
            var next = long.MaxValue;
            if (ciaA.HasValue)
            {
                next = Math.Min(next, ciaA.Value);
            }

            if (ciaB.HasValue)
            {
                next = Math.Min(next, ciaB.Value);
            }

            if (next == long.MaxValue || next > targetCycle)
            {
                return long.MaxValue;
            }

            return next <= currentCycle ? currentCycle : next;
        }

        internal long GetNextAgnusEventCycle(long currentCycle, long targetCycle)
        {
            if (!LiveAgnusDmaEnabled)
            {
                var accepted = Display.NextAcceptedDisplayWordCycle;
                return accepted <= targetCycle ? Math.Max(currentCycle, accepted) : long.MaxValue;
            }

            return Agnus.GetNextWakeCandidateCycle(currentCycle, targetCycle, Display.HasLiveDisplayWork());
        }

        internal long GetNextCpuVisibleAgnusEventCycle(long currentCycle, long targetCycle)
        {
            if (!LiveAgnusDmaEnabled)
            {
                // Even with the general clock disabled, CPU arbitration can
                // leave an accepted display word with an immutable OUT cycle.
                return GetNextAgnusEventCycle(currentCycle, targetCycle);
            }

            var wake = Display.GetNextLiveCopperWakeCandidateCycle(currentCycle, targetCycle) ?? long.MaxValue;
            if (AgnusSlotKernelSelected)
            {
                // The scheduler also asks whether work is due at [cycle, cycle].
                // Its forward Copper wake query deliberately excludes that interval.
                var output = Display.NextAcceptedDisplayWordCycle;
                if (output <= targetCycle)
                    wake = Math.Min(wake, Math.Max(currentCycle, output));
            }
            return wake;
        }

        private void AdvanceDmaBeforeCpuChipAccess(
            AmigaBusAccessTarget target,
            uint address,
            long grantedCycle,
            bool isWrite)
        {
            if (AgnusSlotKernelSelected &&
                target is (AmigaBusAccessTarget.ChipRam or
                    AmigaBusAccessTarget.ExpansionRam or
                    AmigaBusAccessTarget.RealTimeClock or
                    AmigaBusAccessTarget.CustomRegisters))
            {
                // The live slot kernel already admitted every published
                // requester through the granted slot. Re-entering the generic
                // drain here would duplicate DMA and violate the G6 boundary.
                return;
            }

            _hardwareScheduler.DrainForCpuAccess(
                target,
                address,
                grantedCycle,
                isWrite,
                AmigaBusAccessSize.Word,
                allowCopperQuiescentFastPath: false);
        }

        private void AdvanceDmaAfterCpuGrantIfNeeded(
            AmigaBusAccessTarget target,
            uint address,
            long requestedCycle,
            long grantedCycle,
            bool isWrite)
        {
            // Arbitration establishes ownership, but a no-wait CPU grant does
            // not prove that every device timeline has executed its earlier
            // non-conflicting slots. Drain through the grant before the CPU
            // value is sampled or committed so all Chip RAM observations stay
            // in nondecreasing granted-cycle order.
            AdvanceDmaBeforeCpuChipAccess(target, address, grantedCycle, isWrite);
        }

        public long? GetNextCiaInterruptCycle(long maxCycle)
        {
            var ciaA = CiaA.GetNextInterruptCycle(maxCycle);
            var ciaB = CiaB.GetNextInterruptCycle(maxCycle);
            if (!ciaA.HasValue)
            {
                return ciaB;
            }

            if (!ciaB.HasValue)
            {
                return ciaA;
            }

            return Math.Min(ciaA.Value, ciaB.Value);
        }

        internal bool HasPendingCiaInterrupts => _pendingCiaInterrupts.Count != 0;

        internal long NextVerticalBlankCycle => _nextVerticalBlankCycle;

        internal long NextHorizontalSyncCycle => _nextHorizontalSyncCycle;

        internal long LineCycles => _lineCycles;

        public long GetNextStoppedCpuWakeCandidateCycle(long currentCycle, long targetCycle)
        {
            return _agnusBusExecutor.GetNextStoppedCpuInterruptHorizon(
                currentCycle,
                targetCycle,
                cpuInterruptMask: 0).Cycle;
        }

        public long GetNextStoppedCpuWakeCandidateCycle(long currentCycle, long targetCycle, int cpuInterruptMask)
        {
            return _agnusBusExecutor.GetNextStoppedCpuInterruptHorizon(
                currentCycle,
                targetCycle,
                cpuInterruptMask).Cycle;
        }

        public long GetNextCpuBatchWakeCandidateCycle(long currentCycle, long targetCycle)
            => GetNextCpuBatchWakeCandidateCycle(currentCycle, targetCycle, out _);

        public long GetNextCpuBatchWakeCandidateCycle(long currentCycle, long targetCycle, int cpuInterruptMask)
            => GetNextCpuBatchWakeCandidateCycle(currentCycle, targetCycle, cpuInterruptMask, out _);

        public long GetNextCpuBatchWakeCandidateCycle(
            long currentCycle,
            long targetCycle,
            out M68kTraceBatchWakeSource wakeSource)
            => GetNextCpuBatchWakeCandidateCycle(currentCycle, targetCycle, cpuInterruptMask: -1, out wakeSource);

        public long GetNextCpuBatchWakeCandidateCycle(
            long currentCycle,
            long targetCycle,
            int cpuInterruptMask,
            out M68kTraceBatchWakeSource wakeSource)
            => GetNextCpuBatchWakeCandidateCycle(
                currentCycle,
                targetCycle,
                cpuInterruptMask,
                out wakeSource,
                out _);

        internal long GetNextCpuBatchWakeCandidateCycle(
            long currentCycle,
            long targetCycle,
            int cpuInterruptMask,
            out M68kTraceBatchWakeSource wakeSource,
            out AmigaDiskController.SchedulerWakeReason diskWakeReason)
        {
            if (_agnusBusExecutor.ProductionEnabled)
            {
                var horizon = AgnusSlotKernelSelected
                    ? _agnusBusExecutor.GetNextLiveSlotKernelCpuVisibilityHorizon(
                        currentCycle,
                        targetCycle,
                        cpuInterruptMask)
                    : _agnusBusExecutor.GetNextCpuVisibilityHorizon(
                        currentCycle,
                        targetCycle,
                        cpuInterruptMask);
                wakeSource = AgnusBusExecutor.MapLegacyReason(horizon.Reason);
                diskWakeReason = horizon.DiskReason;
                return horizon.Cycle;
            }

            return _hardwareScheduler.GetNextCpuVisibleEventCycle(
                currentCycle,
                targetCycle,
                cpuInterruptMask,
                out wakeSource,
                out diskWakeReason);
        }

        internal CpuVisibilityHorizon GetNextCpuVisibilityHorizon(
            long currentCycle,
            long targetCycle,
            int cpuInterruptMask = -1,
            long externalBoundaryCycle = long.MaxValue)
            => _agnusBusExecutor.GetNextCpuVisibilityHorizon(
                currentCycle,
                targetCycle,
                cpuInterruptMask,
                externalBoundaryCycle);

        private static long MinStoppedWakeCandidate(
            long candidate,
            long currentCycle,
            long targetCycle,
            long? eventCycle,
            M68kTraceBatchWakeSource eventSource,
            ref M68kTraceBatchWakeSource wakeSource)
        {
            if (!eventCycle.HasValue || eventCycle.Value > targetCycle)
            {
                return candidate;
            }

            var cycle = eventCycle.Value <= currentCycle ? currentCycle + 1 : eventCycle.Value;
            if (cycle < candidate)
            {
                wakeSource = eventSource;
                return cycle;
            }

            return candidate;
        }

        public AmigaCia GetCia(AmigaCiaId id)
        {
            return id == AmigaCiaId.A ? CiaA : CiaB;
        }

        public byte AbleCiaInterrupts(AmigaCiaId id, byte value, long cycle)
        {
            return GetCia(id).AbleInterrupts(value, cycle, _pendingCiaInterrupts);
        }

        public byte SetCiaInterrupts(AmigaCiaId id, byte value, long cycle)
        {
            return GetCia(id).SetInterrupts(value, cycle, _pendingCiaInterrupts);
        }

        public void PulseCiaFlag(AmigaCiaId id, long cycle)
        {
            GetCia(id).PulseFlag(cycle, _pendingCiaInterrupts);
        }

        public IReadOnlyList<AmigaCiaInterruptEvent> DrainCiaInterrupts()
        {
            if (_pendingCiaInterrupts.Count == 0)
            {
                return Array.Empty<AmigaCiaInterruptEvent>();
            }

            var count = Math.Min(_pendingCiaInterrupts.Count, _drainedCiaInterruptBuffer.Length);
            for (var i = 0; i < count; i++)
            {
                _drainedCiaInterruptBuffer[i] = _pendingCiaInterrupts[i];
            }

            SortCiaInterrupts(_drainedCiaInterruptBuffer, count);
            _pendingCiaInterrupts.Clear();
            _drainedCiaInterrupts.Reset(_drainedCiaInterruptBuffer, count);
            return _drainedCiaInterrupts;
        }

        private static void SortCiaInterrupts(AmigaCiaInterruptEvent[] events, int count)
        {
            for (var i = 1; i < count; i++)
            {
                var value = events[i];
                var j = i - 1;
                while (j >= 0 && CompareCiaInterrupts(events[j], value) > 0)
                {
                    events[j + 1] = events[j];
                    j--;
                }

                events[j + 1] = value;
            }
        }

        private static int CompareCiaInterrupts(AmigaCiaInterruptEvent left, AmigaCiaInterruptEvent right)
        {
            var cycleCompare = left.Cycle.CompareTo(right.Cycle);
            return cycleCompare != 0 ? cycleCompare : left.Cia.CompareTo(right.Cia);
        }


    }
}
