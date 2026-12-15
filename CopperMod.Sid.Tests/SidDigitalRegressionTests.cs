namespace CopperMod.Sid.Tests;

public sealed class SidDigitalRegressionTests
{
    [Theory]
    [InlineData(SidEmulationProfile.Balanced)]
    [InlineData(SidEmulationProfile.ReferenceMeasured)]
    public void RingSourceIsSampledAtTheSamePhaseForAllThreeRotations(SidEmulationProfile profile)
    {
        foreach (var source in new[] { 0, 1, 2 })
        {
            int target = (source + 1) % 3;
            foreach (var traced in new[] { false, true })
            {
                var sid = CreateSid(SidChipModel.Mos6581, profile);
                if (traced) sid.Trace = new SidCycleTrace();
                sid.TryWrite((ushort)(0xd401 + source * 7), 0xff, 0);
                sid.TryWrite((ushort)(0xd403 + source * 7), 8, 0);
                sid.TryWrite((ushort)(0xd404 + source * 7), 0x60, 0);
                sid.TryWrite((ushort)(0xd404 + target * 7), 0x14, 0);
                sid.TryRead(0xd41b, 43, out _);
                sid.AdvanceTo(43);
                var voices = sid.Chips[0].DebugState.Voices;
                Assert.Equal(0x002a55u, voices[source].Accumulator);
                // The advanced source MSB is high before the saw/pulse bus pulls it down.
                Assert.Equal(0xaa, voices[target].OscillatorReadLatch);
                Assert.Equal(voices[target], sid.GetRegisterChipDebugState(0).Voices[target]);
                if (traced)
                    Assert.Equal(0xaaau, sid.Trace!.Frames.Last(f => f.VoiceIndex == target).WaveformDac);
            }
        }
    }

    [Theory]
    [InlineData(false, SidEmulationProfile.Balanced)]
    [InlineData(true, SidEmulationProfile.Balanced)]
    [InlineData(false, SidEmulationProfile.ReferenceMeasured)]
    [InlineData(true, SidEmulationProfile.ReferenceMeasured)]
    public void LockedNoiseDrivesZeroBeforeFloatingAndStillAppliesSawFeedback(bool newer, SidEmulationProfile profile)
    {
        var chip = CreateSid(newer ? SidChipModel.Mos8580 : SidChipModel.Mos6581, profile).Chips[0];
        chip.Write(0x0e, 255);
        chip.Write(0x0f, 255);
        chip.Write(0x10, 255);
        chip.Write(0x11, 15);
        chip.Write(0x12, 0xc0);
        chip.Render(2048);
        Assert.Equal(0u, chip.DebugState.Voices[2].NoiseShiftRegister);
        chip.Trace = new SidCycleTrace();
        chip.Write(0x10, 0);
        chip.Write(0x11, 0);
        foreach (var (control, expected) in new[] { (0x40, 0xff), (0x80, 0), (0, 0) })
        {
            chip.Write(0x12, (byte)control);
            chip.Render(5);
            Assert.Equal(expected, chip.Read(0x1b));
        }

        var held = chip.Trace.Frames[^1];
        Assert.Equal(0u, held.WaveformDac);
        Assert.Equal(SidAnalog.ScaleWaveformOutput(
            SidAnalog.ConvertWaveformDac12(0, chip.Model, profile), 0, chip.Model, profile), held.WaveformOutput);

        chip.Write(0x12, 0xa0);
        chip.Render(32);
        Assert.Equal(newer, (chip.DebugState.Voices[2].Accumulator & 0x800000) != 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CombinedNoiseDrivesShiftInputOnTestRelease(bool newer)
    {
        foreach (var profile in new[] { SidEmulationProfile.Balanced, SidEmulationProfile.ReferenceMeasured })
        {
            var chip = CreateSid(newer ? SidChipModel.Mos8580 : SidChipModel.Mos6581, profile).Chips[0];
            chip.Write(0x12, 0x98);
            chip.Render(5);
            chip.Write(0x12, 0x90);
            chip.Render(5);
            // Reference vector derived in docs/SID-correctness-audit-2026-12-15.md.
            Assert.Equal(0x432190u, chip.DebugState.Voices[2].NoiseShiftRegister);
            chip.Write(0x12, 0x80);
            chip.Write(0x0e, 255);
            chip.Write(0x0f, 255);
            chip.Render(11);
            Assert.Equal(0x064320u, chip.DebugState.Voices[2].NoiseShiftRegister);
            Assert.Equal(0x6c, chip.Read(0x1b));
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 32)]
    [InlineData(true, 64)]
    public void WriteAtAudioBoundaryDoesNotRewriteRegisterHistory(bool newer, int writes)
    {
        var sid = CreateSid(newer ? SidChipModel.Mos8580 : SidChipModel.Mos6581);
        sid.TryWrite(0xd412, 0x20, 0);
        for (int i = 1; i <= writes; i++) sid.TryWrite(0xd400, 0x37, i);
        if (writes > 0) sid.TryRead(0xd41c, 48, out _);
        sid.AdvanceTo(100);
        sid.TryWrite(0xd40f, 0x10, 100);
        sid.TryRead(0xd41b, 102, out var osc);
        sid.AdvanceTo(102);
        Assert.Equal(0x55, osc);
        Assert.Equal(sid.Chips[0].DebugState.Voices, sid.GetRegisterChipDebugState(0).Voices);
    }

    [Theory]
    [InlineData(false, 0x1d00)]
    [InlineData(true, 0xa2000)]
    public void ClockResetPreservesRemainingModelSpecificBusLifetime(bool newer, int lifetime)
    {
        // Provisional reSIDfp values, subject to chip and temperature variation.
        var model = newer ? SidChipModel.Mos8580 : SidChipModel.Mos6581;
        foreach (int remaining in new[] { 0, 1 })
        {
            var sid = CreateSid(model);
            sid.TryWrite(0xd400, 0x42, 100);
            sid.AdvanceTo(200);
            sid.ResetClock();
            sid.TryRead(0xd400, lifetime - 100 - remaining, out var value);
            Assert.Equal(remaining == 0 ? 0 : 0x42, value);
        }
    }

    [Fact]
    public void ClockResetKeepsTheChargeConsumedByARead()
    {
        var sid = CreateSid(SidChipModel.Mos6581);
        sid.TryWrite(0xd400, 0x42, 100);
        sid.TryRead(0xd400, 200, out var first);
        Assert.Equal(0x42, first);
        sid.AdvanceTo(300);
        sid.ResetClock();
        sid.TryRead(0xd400, (0x1d00 - 100) / 2 - 100, out var expired);
        Assert.Equal(0, expired);
    }

    [Fact]
    public void ClockResetRebasesFutureWritesOnBothTimelines()
    {
        var sid = CreateSid(SidChipModel.Mos6581);
        sid.TryWrite(0xd412, 0x20, 10);
        sid.TryWrite(0xd40f, 0x10, 110);
        sid.AdvanceTo(100);
        sid.ResetClock();
        sid.TryRead(0xd400, 9, out var before);
        sid.TryRead(0xd400, 10, out var after);
        Assert.Equal(0x20, before);
        Assert.Equal(0x10, after);
        sid.TryRead(0xd41b, 12, out var osc);
        sid.AdvanceTo(12);
        Assert.Equal(0x55, osc);
        Assert.Equal(sid.Chips[0].DebugState.Voices, sid.GetRegisterChipDebugState(0).Voices);
        Assert.Equal(0x10, sid.Chips[0].Registers[0x0f]);
    }

    [Fact]
    public void ClockResetDoesNotReviveAnExpiredBus()
    {
        var sid = CreateSid(SidChipModel.Mos6581);
        sid.TryWrite(0xd400, 0x42, 10000);
        sid.AdvanceTo(20000);
        sid.ResetClock();
        sid.TryRead(0xd400, 1, out var value);
        Assert.Equal(0, value);
    }

    private static SidSystem CreateSid(SidChipModel model, SidEmulationProfile profile = SidEmulationProfile.Balanced)
    {
        var sid = new SidSystem([new SidChipPlacement(0, 0xd400)], model, sidEmulationProfile: profile);
        sid.Reset();
        return sid;
    }
}
