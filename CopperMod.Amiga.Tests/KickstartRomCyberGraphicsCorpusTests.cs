using CopperMod.Amiga;
using Xunit.Abstractions;

namespace CopperMod.Amiga.Tests;

/// <summary>
/// Real-ROM corpus probes. Supply a legally obtained ROM with
/// COPPER_AMIGA_KICKSTART_ROM and identify it with COPPER_AMIGA_KICKSTART_VERSION
/// (currently 3.0 or 3.1). ROM hashes are deliberately not part of this corpus.
/// </summary>
public sealed class KickstartRomCyberGraphicsCorpusTests
{
	private const string RomPathVariable = "COPPER_AMIGA_KICKSTART_ROM";
	private const string RomVersionVariable = "COPPER_AMIGA_KICKSTART_VERSION";
	private const uint CompletionMarker = 0x4347_5821; // CGX!
	private readonly ITestOutputHelper _output;

	public KickstartRomCyberGraphicsCorpusTests(ITestOutputHelper output)
		=> _output = output;

	[Fact]
	public void MC68040FetchesOpenLibraryGatewayAndReturnsToBootBlock()
	{
		using var machine = new Machine(MachineOptions
			.ForProfile(MachineProfile.A500Pal512KBoot)
			.WithCpu(AmigaM68kCoreFactory.Default, M68kBackendKind.AccurateM68040)
			.WithRtgVram(16L * 1024 * 1024)
			.WithLiveAgnusDma(false));
		var boot = new AmigaBootController(machine);
		boot.StartBootFromDisk(CreateCyberGraphicsOpenLibraryProbeAdf());
		var cpu = machine.Cpu;
		for (var i = 0; i < 3; i++)
		{
			cpu.ExecuteInstruction();
		}

		Assert.True(machine.Bus.HasHostGateway(cpu.State.ProgramCounter));
		cpu.ExecuteInstruction();
		Assert.Equal(0xFF00, cpu.State.LastOpcode);
		cpu.ExecuteInstruction(); // Library open continuation
		cpu.ExecuteInstruction(); // Completion marker
		Assert.Equal(CompletionMarker, cpu.State.D[7]);
		Assert.NotEqual(0u, boot.CyberGraphics.LibraryBase);
		Assert.Equal(boot.CyberGraphics.LibraryBase, cpu.State.D[0]);
	}

	public sealed class CyberGraphicsRomTheoryAttribute : TheoryAttribute
	{
		public CyberGraphicsRomTheoryAttribute()
		{
			if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(RomPathVariable)) &&
				string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(RomVersionVariable)))
			{
				Skip = $"Set {RomPathVariable} and {RomVersionVariable} to run the real-ROM probe.";
			}
		}
	}

	[CyberGraphicsRomTheory]
	[InlineData(true)]
	[InlineData(false)]
	public void CyberGraphicsOpenLibraryProbeIsAvailableToRealKickstart(bool liveDma)
	{
		var (rom, version) = LoadConfiguredRom();
		var major = BigEndian.ReadUInt16(rom, 12, "Kickstart version");
		var revision = BigEndian.ReadUInt16(rom, 14, "Kickstart revision");
		var description = $"Kickstart {major}.{revision}, live DMA={liveDma}";
		_output.WriteLine(description);
		Assert.Equal(version == KickstartVersion.Kickstart31 ? 40 : 39, major);

		using var machine = new Machine(MachineOptions
			.ForProfile(MachineProfile.A500Pal512KBoot)
			.WithCpu(AmigaM68kCoreFactory.Default, M68kBackendKind.AccurateM68040)
			.WithRtgVram(16L * 1024 * 1024)
			.WithKickstart(KickstartConfiguration.FromRomImage(version, rom))
			.WithLiveAgnusDma(liveDma));
		var boot = new AmigaBootController(machine);
		boot.StartKickstartRomBoot(CreateCyberGraphicsOpenLibraryProbeAdf());

		var state = machine.Cpu.State;
		for (var batch = 0; batch < 25; batch++)
		{
			boot.ContinueExecution(200_000);
			if (state.D[7] == CompletionMarker && machine.Bus.ReadWord(state.ProgramCounter) == 0x60FE)
			{
				var library = boot.CyberGraphics;
				_output.WriteLine($"OpenLibrary returned D0={state.D[0]:X8}, installed base={library.LibraryBase:X8}, open count={library.OpenCount}.");
				Assert.NotEqual(0u, library.LibraryBase);
				Assert.Equal(library.LibraryBase, state.D[0]);
				Assert.True(library.OpenCount > 0, "CyberGraphX has no open reference after OpenLibrary.");
				return;
			}
		}

		Assert.Fail($"CyberGraphX probe did not finish with {description}. PC={state.ProgramCounter:X8}, D0={state.D[0]:X8}, D7={state.D[7]:X8}, base={boot.CyberGraphics.LibraryBase:X8}, halted={state.Halted}");
	}

	internal static AmigaDiskImage CreateCyberGraphicsOpenLibraryProbeAdf()
	{
		var data = new byte[AmigaDiskImage.StandardAdfSize];
		data[0] = (byte)'D';
		data[1] = (byte)'O';
		data[2] = (byte)'S';

		const int entry = 0x0C;
		const int nameOffset = 0x1E;
		var offset = entry;
		WriteWord(data, ref offset, 0x43FA); // LEA cybergraphics.library(PC),A1
		WriteWord(data, ref offset, checked((ushort)(nameOffset - (entry + 2))));
		WriteWord(data, ref offset, 0x7000); // MOVEQ #0,D0
		WriteWord(data, ref offset, 0x4EAE); // JSR OpenLibrary(A6)
		WriteWord(data, ref offset, unchecked((ushort)-552));
		WriteWord(data, ref offset, 0x2E3C); // MOVE.L #CompletionMarker,D7 (preserve D0)
		WriteLong(data, ref offset, CompletionMarker);
		WriteWord(data, ref offset, 0x60FE); // BRA.S *
		foreach (var value in "cybergraphics.library"u8)
		{
			data[offset++] = value;
		}

		data[offset] = 0;
		BigEndian.WriteUInt32(data, 4, CalculateBootChecksum(data.AsSpan(0, 1024)));
		return AmigaDiskImage.FromAdfBytes(data, "cgx-openlibrary-probe.adf");
	}

	private static (byte[] Rom, KickstartVersion Version) LoadConfiguredRom()
	{
		var path = Environment.GetEnvironmentVariable(RomPathVariable);
		var versionValue = Environment.GetEnvironmentVariable(RomVersionVariable);
		if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(versionValue))
		{
			throw new InvalidOperationException($"Set both {RomPathVariable} and {RomVersionVariable} for the CyberGraphX probe.");
		}

		var version = versionValue.Trim() switch
		{
			"3.0" or "30" => KickstartVersion.Kickstart30,
			"3.1" or "31" => KickstartVersion.Kickstart31,
			_ => throw new InvalidOperationException(
				$"{RomVersionVariable} must be 3.0 or 3.1 because CyberGraphX requires Kickstart 3.0 or newer; received '{versionValue}'.")
		};

		return (File.ReadAllBytes(path), version);
	}

	private static void WriteWord(byte[] target, ref int offset, ushort value)
	{
		BigEndian.WriteUInt16(target, offset, value);
		offset += 2;
	}

	private static void WriteLong(byte[] target, ref int offset, uint value)
	{
		BigEndian.WriteUInt32(target, offset, value);
		offset += 4;
	}

	private static uint CalculateBootChecksum(ReadOnlySpan<byte> bootBlock)
	{
		var sum = 0u;
		for (var offset = 0; offset < 1024; offset += 4)
		{
			var value = BigEndian.ReadUInt32(bootBlock, offset, "boot checksum word");
			var previous = sum;
			sum += value;
			if (sum < previous)
			{
				sum++;
			}
		}

		return ~sum;
	}
}
