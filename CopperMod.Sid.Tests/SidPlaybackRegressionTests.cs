using CopperMod.Abstractions;

namespace CopperMod.Sid.Tests;

public sealed class SidPlaybackRegressionTests
{
    [Theory]
    [InlineData(0x42, 0xd420)]
    [InlineData(0xf0, 0xdf00)]
    [InlineData(0, 0xdf00)]
    public void DeclaredSidTakesPrecedenceOverDigimax(byte placement, ushort address)
    {
        var machine = new C64Machine(SidParser.Parse(SidFixtureBuilder.CreatePsid(
            [0x60, 0x60], playAddress: 0x1001, version: 3, secondSidAddress: placement)));
        machine.Reset(0);
        byte[] values = [0x12, 0x34, 0x56, 0x07];
        for (int i = 0; i < values.Length; i++)
            machine.Write((ushort)(address + i), values[i]);

        if (placement == 0)
        {
            Assert.Empty(machine.SidWrites);
            Assert.Equal(values, machine.DigimaxWrites.Select(w => w.Value));
        }
        else
        {
            Assert.Empty(machine.DigimaxWrites);
            Assert.Equal(values, machine.Sid.Chips[1].Registers[..4]);
            Assert.Equal(values[^1], machine.Read(address));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CiaTimerAndPlayCallsStayInStepAcrossIdleCycles(bool reprogram)
    {
        // INIT starts a 1024-cycle timer. PLAY copies its low byte to the SID,
        // optionally changing the reload period to 512 cycles.
        byte[] play = reprogram
            ? [0xad, 4, 0xdc, 0x8d, 0, 0xd4, 0xa9, 1, 0x8d, 5, 0xdc, 0x60]
            : [0xad, 4, 0xdc, 0x8d, 0, 0xd4, 0x60];
        using var song = LoadCiaSong(
            [0xa9, 0xff, 0x8d, 4, 0xdc, 0xa9, 3, 0x8d, 5, 0xdc, 0xa9, 0x11, 0x8d, 0x0e, 0xdc, 0x60],
            play);
        for (int i = 0; i < 6; i++) RenderTick(song);

        Assert.Equal(6, song.SidWrites.Count);
        Assert.All(song.SidWrites, write => Assert.Equal(0xf5, write.Value));
        long period = reprogram ? 512 : 1024;
        for (int i = 1; i < 6; i++)
            Assert.Equal(7 + 1024 + (i - 1) * period, song.SidWrites[i].Cycle);
    }

    [Fact]
    public void VbiWaitAdvancesRasterThroughTheWholeFrame()
    {
        var machine = new C64Machine(SidParser.Parse(SidFixtureBuilder.CreatePsid(
            [0x60, 0xad, 0x12, 0xd0, 0x8d, 0, 0xd4, 0x60], playAddress: 0x1001)));
        machine.Reset(0);
        var before = machine.DebugState.Vic;
        machine.RenderFrame([], new AudioRenderOptionsAdapter(48000, 1), [], machine.Clock.CyclesPerFrame);
        Assert.Equal(0, Assert.Single(machine.SidWrites).Value);
        Assert.Equal(before.RasterLine, machine.DebugState.Vic.RasterLine);
        Assert.Equal(before.RasterCycle, machine.DebugState.Vic.RasterCycle);
    }

    [Fact]
    public void LastPotReadInInitStillDrivesBusAtPlayEntry()
    {
        using var song = LoadCiaSong(
            [0xa9, 0x42, 0x8d, 0, 0xd4, 0xad, 0x19, 0xd4, 0x60],
            [0xad, 0, 0xd4, 0x8d, 1, 0xd4, 0x60]);
        RenderTick(song);
        Assert.Equal(0xff, Assert.Single(song.SidWrites, w => w.Register == 1).Value);
    }

    [Fact]
    public void OscillatorPollingAcrossSampleBoundariesIsTraceInvariant()
    {
        var module = SidParser.Parse(SidFixtureBuilder.CreatePsid(
            [0xa9, 0x80, 0x8d, 0x0f, 0xd4, 0xa9, 0x21, 0x8d, 0x12, 0xd4,
             0xa9, 0xf0, 0x8d, 0x14, 0xd4, 0xa9, 0x0f, 0x8d, 0x18, 0xd4, 0x60,
             0xa2, 0, 0xad, 0x1b, 0xd4, 0xca, 0xd0, 0xfa, 0x60],
            playAddress: 0x1015, speed: 1));
        float[] Render(SidCycleTrace? trace)
        {
            var machine = new C64Machine(module);
            machine.Reset(0);
            machine.Sid.Trace = trace;
            machine.Sid.ConfigureOutput(48000);
            var cycles = machine.PsidCiaTimerAIntervalCycles;
            var clock = new SidSampleClock(machine.Clock.CpuCyclesPerSecond, 48000);
            var targets = clock.PeekSampleTargets(0, cycles);
            var output = new float[targets.Length];
            var fractions = new double[targets.Length];
            clock.FillSampleFractions(fractions);
            machine.RenderFrame(output, new AudioRenderOptionsAdapter(48000, 1), targets, cycles, fractions);
            return output;
        }

        var trace = new SidCycleTrace();
        Assert.Equal(Render(null), Render(trace));
        Assert.NotEmpty(trace.Frames);
    }

    [Fact]
    public void RsidV4MapsAllThreeChips()
    {
        var data = SidFixtureBuilder.CreateRsid([0x60]);
        data[5] = 4;
        data[0x7a] = 0x42;
        data[0x7b] = 0x44;
        Assert.Equal(new ushort[] { 0xd400, 0xd420, 0xd440 },
            SidParser.Parse(data).Chips.Select(c => c.BaseAddress));
    }

    [Fact]
    public void RsidZeroInitUsesValidatedRamLoadAddress()
    {
        var module = SidParser.Parse(SidFixtureBuilder.CreateRsid([0x60], initAddress: 0));
        Assert.Equal(0x1000, module.InitAddress);
        Assert.Throws<UnsupportedModuleFormatException>(() =>
            SidParser.Parse(SidFixtureBuilder.CreateRsid([0x60], loadAddress: 0xd400, initAddress: 0)));
        var basic = SidFixtureBuilder.CreateBasicRsid((10, new byte[] { 0x80 }));
        Assert.Equal(0, SidParser.Parse(basic).InitAddress);
        basic[10] = 0x10;
        Assert.Throws<UnsupportedModuleFormatException>(() => SidParser.Parse(basic));
    }

    [Theory]
    [InlineData(1, 0, 1u, true)]
    [InlineData(2, 0x26, 1u, true)]
    [InlineData(2, 0x24, 1u, false)]
    [InlineData(3, 0x26, 0x80000000u, false)]
    [InlineData(4, 0x24, 0x80000000u, true)]
    public void Subtune33UsesTheSameSpeedBitForSchedulingAndIrqSetup(
        ushort version, ushort flags, uint speed, bool cia)
    {
        var data = SidFixtureBuilder.CreatePsid([0x60, 0x60], playAddress: 0x1001,
            songs: 33, startSong: 33, version: version, flags: flags, speed: speed);
        if (version == 1)
        {
            data[7] = 0x76;
            data = [.. data[..0x76], .. data[0x7c..]];
        }
        var module = SidParser.Parse(data);
        var machine = new C64Machine(module);
        machine.Reset(32);
        Assert.Equal(cia, (machine.DebugState.Cia1.InterruptMask & 1) != 0);
        Assert.Equal(cia ? machine.PsidCiaTimerAIntervalCycles : machine.Clock.CyclesPerFrame,
            SidSong.GetCurrentTickCycleCount(module, 32, machine));
    }

    private static SidSong LoadCiaSong(byte[] init, byte[] play) =>
        (SidSong)new SidFormat().Load(SidFixtureBuilder.CreatePsid([.. init, .. play],
            playAddress: (ushort)(0x1000 + init.Length), songs: 1, startSong: 1, speed: 1));

    private static void RenderTick(SidSong song)
    {
        var options = new AudioRenderOptions(48000, 1);
        song.RenderTick(new float[song.GetCurrentTickFrameCount(options)], options);
    }
}
