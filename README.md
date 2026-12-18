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

`CopperMod.Amiga` imports the shared graphics.library image layout from
`CopperStart/native/CopperStart.Graphics/Firmware`. The separate
`CopperMod.Amiga.Emulator` integration imports its replacement-OS services and
boot controller from CopperStart. Check out CopperStart beside CopperMod, or set
`-p:CopperStartRoot=<absolute checkout path>` when building the Amiga core or its
consumers (including AHX), the complete solution, or its integration tests. Hardware,
disk/filesystem adapters and raster providers remain in CopperMod. This shared
source import preserves the existing assembly and has no duplicate service tree
here. The ownership move and existing integration build gaps are documented in
`CopperStart/Docs/CopperModHostSourceMove.md`.

For this development cutover, use CopperStart's `codex/copperstart-native-graphics-20261017` branch
at [commit 65a37e1](https://github.com/ilehtoranta/CopperStart/commit/65a37e1837d728484df39ace69c743294b03530c),
or a descendant containing `host/CopperStart.CopperMod` and
`native/CopperStart.Graphics/Firmware`. CopperStart's default
`main` branch does not yet contain this shared host integration.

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
| [Copper68k](https://github.com/ilehtoranta/Copper68k) | Standalone Motorola 68000-family CPU emulation; consumers pin NuGet 1.5.36. |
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
