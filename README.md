# CopperMod

CopperMod is a terminal music player for classic tracker and chip music, with
reusable C# playback libraries and a command-line audio exporter.

[![CopperMod.Med](https://img.shields.io/nuget/v/CopperMod.Med?label=CopperMod.Med)](https://www.nuget.org/packages/CopperMod.Med)
[![CopperMod.ProTracker](https://img.shields.io/nuget/v/CopperMod.ProTracker?label=CopperMod.ProTracker)](https://www.nuget.org/packages/CopperMod.ProTracker)
[![CopperMod.Sid](https://img.shields.io/nuget/v/CopperMod.Sid?label=CopperMod.Sid)](https://www.nuget.org/packages/CopperMod.Sid)
[![CopperMod.Cust](https://img.shields.io/nuget/v/CopperMod.Cust?label=CopperMod.Cust)](https://www.nuget.org/packages/CopperMod.Cust)

## Formats

- **MED / OctaMED:** MMD0–MMD3 parsing and Amiga-style playback.
- **ProTracker MOD:** four-channel playback with Amiga-style sample output.
- **AHX0 / AHX1:** playback through the original 68000 replay routine; requires
  a locally supplied, hash-verified AHX 2.3d replay binary.
- **SID / RSID:** C64/SID emulation with cycle-counted register scheduling.
- **Amiga CUST:** custom-player execution in an Amiga/Paula playback sandbox.
- **TFMX:** automatic EaglePlayer replayer selection, companion samples and
  subsongs through the normal player and exporter. Keep `.tfx`/`.sam` files
  together, or use `mdat.name`/`smpl.name`. The authenticated replay binary is
  acquired from Aminet on first use and cached for offline playback.

Replay accuracy is a work in progress. Advanced effects, difficult RSID tunes
and SID analog behavior remain areas of ongoing development. Music files and
third-party replay binaries are not distributed with the player.
CopperStart ROM binaries and music files are excluded from public release
archives. Standalone playback uses the C# host firmware.

## Build and run

Requires the .NET 11 SDK. The terminal player uses Terminal.Gui and NAudio.

```powershell
dotnet build CopperMod/CopperMod.csproj -c Release
dotnet run --project CopperMod -c Release -- "path/to/tune.sid"
dotnet run --project CopperMod -c Release -- "path/to/Cyber Swats.tfx"
```

Without a filename, the player tries the default MED test tune if it is available
locally.

The player also opens ZIP and Amiga LhA/LZH archives. Playable members are
ordered by path; use the track buttons to move between them, independently of
the subtune buttons. Use Tracks to view the list and enter a track number to
select it. The next track starts when a tune reaches its natural end;
looping tunes require manual navigation. Companion files are read from the same
archive directory. Nested archives are not supported.

Use an 80-column or wider terminal. Prev file and Next file check the current
folder and adjacent album folders, including their subfolders. They skip
unrecognized files, archives without playable members, links and files over
256 MiB. Use Load to open a file directly. Waveform controls require a
Sixel-capable terminal on Windows 11 or later.

The Amiga core imports the graphics.library firmware layout from
[CopperStart at 041d050](https://github.com/ilehtoranta/CopperStart/tree/041d0506b2d1608c06c5fdd04f23498461485397).
The emulator also compiles CopperStart's boot controller and OS services.
CopperMod owns the hardware, media adapters and raster providers.

For the full solution and Amiga integration tests, check out CopperStart,
CopperFS and CopperSharp68k beside CopperMod. Use the CopperFS and CopperSharp68k
revisions in [CopperStart's dependency manifest](https://github.com/ilehtoranta/CopperStart/blob/041d0506b2d1608c06c5fdd04f23498461485397/build/dependencies.json).
CI uses this same set of revisions. For custom locations, pass absolute paths
with `-p:CopperStartRoot=...`, `-p:CopperFSRoot=...` and `-p:CopperSharp68kRoot=...`.
The player and AHX projects only need the CopperStart checkout.

```powershell
dotnet test CopperMod.Amiga.Tests -c Release
dotnet test CopperMod.Amiga.Graphics.Tests -c Release
dotnet test CopperMod.Amiga.Bootstrap.Tests -c Release
```

## Export audio

`CopperMod.Tools` renders supported modules without opening the player:

```powershell
dotnet run --project CopperMod.Tools -- render "path/to/tune.mod" --out tune.wav --seconds 30
dotnet run --project CopperMod.Tools -- render "path/to/tune.sid" --out tune.pcm --seconds 30
dotnet run --project CopperMod.Tools -- render "path/to/tune.sid" --out tune.mp3 --seconds 30 --mp3-bitrate 192
dotnet run --project CopperMod.Tools -- render "path/to/tunes.lha" --archive-member "music/tune.mod" --out tune.wav --seconds 30
```

The packaged player includes the same exporter:

```powershell
CopperMod.exe --render "path\Cyber Swats.tfx" --out tune.wav --seconds 30
CopperMod.exe --version
```

WAV output is 32-bit float; raw PCM is interleaved little-endian Float32.
MP3 export uses the Windows Media Foundation encoder. See the
[export tool reference](CopperMod.Tools/README.md) for output shaping,
voice selection, duration detection and other options.

EaglePlayer replay can be tested separately through the shared Amiga audio host:

```powershell
.\scripts\Render-EaglePlayer.ps1 -InputPath "path\Cyber Swats.tfx" -OutputPath "Cyber Swats.wav" -Player tfmx-pro -Seconds 30
```

Keep both `.tfx` and `.sam` files in the same directory, or pass an archive
and select the tune with `-ArchiveMember 'music/tune.tfx'`. The script
requires the .NET 11 SDK and acquires the authenticated EaglePlayer binary on
first use. Output is stereo Float32 WAV at 44.1 kHz; `-SubSong` selects a
zero-based subsong. This render path is independent of the terminal player's
format registry.

## Reusable libraries

Playback backends render audio in small slices and can be used independently
of the terminal application.

| Component | Purpose |
| --- | --- |
| [CopperMod.Abstractions](https://www.nuget.org/packages/CopperMod.Abstractions) | Module loading and audio-rendering interfaces. |
| [CopperMod.Med](https://www.nuget.org/packages/CopperMod.Med) | MED / OctaMED parser and renderer. |
| [CopperMod.ProTracker](https://www.nuget.org/packages/CopperMod.ProTracker) | ProTracker MOD parser and renderer. |
| CopperMod.Ahx | AHX loading and original 68000 replay integration. |
| [CopperMod.Sid](https://www.nuget.org/packages/CopperMod.Sid) | PSID / RSID parsing and emulation. |
| [CopperMod.Cust](https://www.nuget.org/packages/CopperMod.Cust) | Amiga custom-player and Paula playback sandbox. |
| [Copper68k](https://github.com/ilehtoranta/Copper68k) | Standalone Motorola 68000-family CPU emulation; consumers pin NuGet 1.5.38. |
| [CopperFloat](CopperFloat/README.md) | Deterministic, allocation-free extended 80-bit arithmetic. |
| [Copper6510](Copper6510/README.md) | MOS 6510 CPU emulation. |
| CopperMod.Amiga | Shared Amiga emulation used by the Cust and AHX backends. |
| CopperMod.Rendering | Format registration and offline-rendering helpers. |

For example:

```powershell
dotnet add package CopperMod.Med
dotnet add package CopperMod.ProTracker
dotnet add package CopperMod.Sid
```

## Development

Tests live alongside their components. Run the relevant project when changing
a backend or shared library, for example:

```powershell
dotnet test CopperMod.Med.Tests/CopperMod.Med.Tests.csproj -c Release
dotnet test CopperMod.ProTracker.Tests/CopperMod.ProTracker.Tests.csproj -c Release
dotnet test CopperMod.Ahx.Tests/CopperMod.Ahx.Tests.csproj -c Release
```

For CPU development and tests, see the [Copper68k migration notes](docs/COPPER68K_STANDALONE_MIGRATION.md).

Some integration tests require local reference programs or media. Their absence
is not evidence that the corresponding emulation behavior has been verified.

To run the native graphics tests against a legally obtained 512 KiB Kickstart
3.1 A500 ROM (40.63), set the path locally and pass it to the test host.
These settings apply only to this run. Keep the ROM outside the repository.

```powershell
$rom = (Resolve-Path 'D:\path\to\kickstart-3.1-a500.rom').Path
dotnet test CopperMod.Amiga.Tests -c Release `
  --environment "COPPER_AMIGA_KICKSTART_ROM=$rom" `
  --environment "COPPER_AMIGA_KICKSTART_VERSION=3.1" `
  --filter "FullyQualifiedName~KickstartRomLayersDifferentialTests.NativeGraphics|FullyQualifiedName~KickstartRomLayersDifferentialTests.NativeReplacementMonitor"
```

With both settings absent, the 26 ROM-dependent methods are skipped. With
the ROM configured, xUnit expands their PAL, NTSC and other inputs into
individual test cases.

### Full Amiga integration suite

Run the unfiltered Release suite with both legally obtained raw ROMs outside
the checkout. Use PowerShell 7 and the same dependency checkouts as CI.

```powershell
./scripts/test-amiga-full.ps1 -Kickstart31 'D:\path\to\kickstart-3.1-a500.rom' `
  -Kickstart30 'D:\path\to\kickstart-3.0-a1200.rom'
```

The script also accepts `COPPER_AMIGA_KICKSTART_ROM` (A500 40.63) and
`COPPER_AMIGA_A1200_KICKSTART_30_ROM` (A1200 39.106) as defaults. It sets
the shared version to 3.1 for the test host. Use `-CopperStartRoot`,
`-CopperFSRoot` and `-CopperSharp68kRoot` for nonstandard checkout paths.

The command checks ROM lengths and revision headers, then requires a successful
test process and a complete TRX report with every case passing. Any failure,
skip or total below the 21,478-case baseline fails the run. New tests can
increase the total. Each run writes `artifacts/amiga-full/<run-id>/full.trx`.
Keep these reports private because test output can include local paths.

For GitHub Actions, configure an isolated Windows runner with the `amiga-roms`
label, PowerShell 7, and both ROM path variables in its service environment.
Use a runner restricted to trusted workflows on `main`. Keep the ROMs outside
the runner workspace. The job uses the existing `COPPERSTART_READ_TOKEN` and
the dependency revisions from the regular build. It does not upload ROMs or
TRX files.

- For a manual run, select **CI → Run workflow** on `main` and enable
  **Run the full Amiga suite on main with runner-local ROMs**.
- To run on every push to `main`, set the repository variable
  `AMIGA_FULL_ON_MAIN` to `true` after provisioning the runner.
- Pull requests run the ROM-free report validation tests on hosted CI.
  The ROM-backed job is excluded from pull requests.

For standalone A1200 tests the shared ROM with version 3.0 remains a fallback.
Without a compatible selection those tests report a skip.

Package build and publication helpers are under `scripts/nuget`. Windows
self-contained and framework-dependent player archives are produced by
`scripts/release/publish-coppermod.ps1`; the corresponding release helper uses
GitHub CLI. Review artifacts before publishing.

The static project website is under `docs`.

## Related project

[CopperScreen](https://github.com/ilehtoranta/CopperScreen) is the native Amiga
emulator application, including the Lightweight A500 engine and CopperDisk.

## License

MIT; see [LICENSE](LICENSE) and [third-party notices](THIRD-PARTY-NOTICES.md).

CopperStart native production ROMs use a versioned, private bootstrap setup
extension before native OS startup. See
[CopperStart bootstrap ABI](CopperMod.Amiga/CopperStartBootstrap.md) for the
protocol, missing-handler behavior and the focused emulator test command.
