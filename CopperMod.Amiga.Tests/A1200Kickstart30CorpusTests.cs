using Xunit.Abstractions;

namespace CopperMod.Amiga.Tests;

/// <summary>
/// Opt-in acceptance gate for a legally obtained A1200 Kickstart 3.0 ROM.
/// The ROM is intentionally neither committed nor identified by a fixed hash.
/// </summary>
public sealed class A1200Kickstart30CorpusTests
{
    private const string A1200RomPathVariable = "COPPER_AMIGA_A1200_KICKSTART_30_ROM";
    private const string RomPathVariable = "COPPER_AMIGA_KICKSTART_ROM";
    private const string RomVersionVariable = "COPPER_AMIGA_KICKSTART_VERSION";
    private readonly ITestOutputHelper _output;

    public A1200Kickstart30CorpusTests(ITestOutputHelper output) => _output = output;

    public sealed class A1200RomTheoryAttribute : TheoryAttribute
    {
        public A1200RomTheoryAttribute()
        {
            if (ConfiguredRomPath() is null)
            {
                Skip = $"Requires an A1200 Kickstart 3.0 ROM (39.106) in {A1200RomPathVariable}.";
            }
        }
    }

    [A1200RomTheory]
    [InlineData((int)MachineProfile.A1200AgaPal)]
    [InlineData((int)MachineProfile.A1200AgaNtsc)]
    public void Revision39106ReachesAnAnimatedEmptyDiskPrompt(int profileValue)
    {
        var path = ConfiguredRomPath();
        Assert.True(File.Exists(path), $"Set {A1200RomPathVariable} to an existing A1200 Kickstart 3.0 ROM.");
        var rom = File.ReadAllBytes(path);
        Assert.True(rom.Length >= 16, "Kickstart ROM is too short to contain its resident metadata.");
        Assert.Equal(39, BigEndian.ReadUInt16(rom, 12, "Kickstart version"));
        Assert.Equal(106, BigEndian.ReadUInt16(rom, 14, "Kickstart revision"));

        var profile = (MachineProfile)profileValue;
        using var machine = new Machine(MachineOptions.ForProfile(profile)
            .WithKickstart(KickstartConfiguration.FromRomImage(KickstartVersion.Kickstart30, rom)));
        var boot = new AmigaBootController(machine);
        boot.StartKickstartRomBoot();

        long frameStart = 0;
        var pixels = new uint[machine.Bus.Display.Width * machine.Bus.Display.Height];
        var recentHashes = new Queue<ulong>();
        var observedProgramCounters = new HashSet<uint>();
        var observedCopperPointers = new HashSet<uint>();
        const int maximumFrames = 600;

        for (var frame = 0; frame < maximumFrames; frame++)
        {
            // Kickstart can change field length. Follow the same beam clock as live DMA.
            var frameStop = machine.Bus.GetNextFrameStartCycle(frameStart);
            machine.Bus.Display.BeginPresentationFrame(
                new PresentationFrameTarget(pixels), frameStart, frameStop);
            var result = boot.ContinueExecutionUntilCycle(frameStop, maxInstructions: 250_000);
            machine.Bus.Display.CompletePresentationFrame(frameStop);
            frameStart = frameStop;

            Assert.Empty(result.Diagnostics);
            Assert.False(machine.Cpu.State.Halted);
            Assert.Empty(machine.Bus.AgaUnsupportedFeatureTrace);
            observedProgramCounters.Add(machine.Cpu.State.ProgramCounter);
            observedCopperPointers.Add(machine.Bus.AgnusRegisters.CopperListPointer1);

            recentHashes.Enqueue(HashFrame(pixels));
            if (recentHashes.Count > 90)
            {
                recentHashes.Dequeue();
            }

            // The disk prompt has a stable background and a periodically changing
            // disk/drive animation. Requiring multiple late-frame phases avoids
            // accepting a static early-boot display.
            if (frame >= 120 && recentHashes.Distinct().Count() >= 3)
            {
                _output.WriteLine($"{profile} reached animated display phases after {frame + 1} frames using {path}.");
                Assert.True(observedProgramCounters.Count > 8, "CPU did not make sustained progress.");
                Assert.True(observedCopperPointers.Count > 1, "Copper list did not progress.");
                return;
            }
        }

        Assert.Fail($"{profile} did not reach an animated empty-disk display within {maximumFrames} frames.");
    }

    private static string? ConfiguredRomPath()
        => SelectRomPath(Environment.GetEnvironmentVariable(A1200RomPathVariable),
            Environment.GetEnvironmentVariable(RomPathVariable),
            Environment.GetEnvironmentVariable(RomVersionVariable));

    private static string? SelectRomPath(string? dedicated, string? shared, string? version)
    {
        if (!string.IsNullOrWhiteSpace(dedicated))
        {
            return dedicated;
        }

        // Preserve the single-ROM configuration for standalone 3.0 runs.
        return version?.Trim() is "3.0" or "30" ? shared ?? string.Empty : null;
    }

    [Theory]
    [InlineData("a1200", "a500", "3.1", "a1200")]
    [InlineData("a1200", null, null, "a1200")]
    [InlineData(null, "a1200", "3.0", "a1200")]
    [InlineData(null, "a500", "3.1", null)]
    [InlineData(null, null, null, null)]
    public void SelectsOnlyCompatibleRomPaths(string? dedicated, string? shared, string? version, string? expected)
        => Assert.Equal(expected, SelectRomPath(dedicated, shared, version));

    private static ulong HashFrame(ReadOnlySpan<uint> pixels)
    {
        var hash = 14695981039346656037UL;
        foreach (var pixel in pixels)
        {
            hash ^= pixel;
            hash *= 1099511628211UL;
        }
        return hash;
    }
}
