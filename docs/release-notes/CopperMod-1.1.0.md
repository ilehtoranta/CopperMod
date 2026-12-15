# CopperMod 1.1.0

ProTracker and MED now play samples from the first frame of the trigger tick.
This removes the extra silence on note starts and retriggers while preserving
programmed tracker delays. CUST and TFMX replayers that request an audio DMA
wait now follow Paula's startup and shutdown events.

Open ZIP and LhA/LZH archives directly. Use Tracks to select a song and the
subtune controls to navigate within it. Keep companion files in the same
archive directory.

The terminal player fits 80-column windows. Archive controls appear when an
archive is loaded, and waveform controls appear on terminals with Sixel support.
Stop resets playback to the beginning. Previous and next file skip unrelated
files and archives without recognized tracks.

TFMX songs now load through the normal player and command-line exporter. Amiga
EaglePlayer routines run inside CopperMod's existing 68k/Paula playback host,
including companion samples, subsongs, reset, time seeking and channel waveforms.
The replayer's format check selects the matching TFMX variant.

Keep `.tfx` and `.sam` files together, or use the Amiga `mdat.name` / `smpl.name`
convention. On first use the player
downloads and verifies the required EaglePlayer binary from its registered
Aminet archive. A cached or manually configured binary supports offline playback.

SID playback includes timing, bus state and waveform fixes. Loop detection now tolerates up to one raster line of call-start jitter in
scheduled PSID players. Register values, write order and timing between writes
remain checked. Larger programmed delays and continuous-program timing remain
significant.

```powershell
CopperMod.exe "C:\Music\Cyber Swats.tfx"
CopperMod.exe --render "C:\Music\Cyber Swats.tfx" --out voice.wav --seconds 6
CopperMod.exe --version
```

The framework-dependent archive requires .NET 11. The Windows x64 archive
includes its runtime. Neither archive includes CopperStart ROMs, original Amiga
ROMs, music files or third-party replayer binaries. The standalone player uses
its C# host firmware and does not require the CopperStart checkout.
