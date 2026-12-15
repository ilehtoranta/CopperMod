# SID correctness audit · 2026-12-15

The original audit below describes commit `1bd95e55a08037ffa46fcbb5b66c9d03577dcfe9` on Windows with .NET SDK 11.0.100. Line references and observations in the audit refer to that revision.

## Follow-up verification

The first run of the new reproductions against the audited revision produced 25 failures and five passing controls. The corrected build passes all of those cases. The following tests record the fixes.

| Area | Regression coverage |
|---|---|
| 1, 2 and format compatibility | [Machine and playback tests](../CopperMod.Sid.Tests/SidPlaybackRegressionTests.cs) cover SID and DigiMAX routing, continuous and reprogrammed timer periods, raster advancement, all three header cases and the subtune 33 controls. |
| 3 and 4 | [Digital tests](../CopperMod.Sid.Tests/SidDigitalRegressionTests.cs) cover voice rotation, locked noise, floating DAC output and saw feedback on the applicable models and profiles. |
| 5 and 6 | [Digital tests](../CopperMod.Sid.Tests/SidDigitalRegressionTests.cs) cover boundary writes, compaction, bus decay, charge consumed by reads and pending writes across a clock reset. [Machine tests](../CopperMod.Sid.Tests/SidPlaybackRegressionTests.cs) exercise a last POTX read in INIT. |
| 7 | [Playback tests](../CopperMod.Sid.Tests/SidPlaybackRegressionTests.cs) require exact audio sample equality during OSC3 polling. [Readback tests](../CopperMod.Sid.Tests/SidReadbackTests.cs) check trace emission when audio catches up. |
| Reference comparisons | [Chip tests](../CopperMod.Sid.Tests/SidChipTests.cs) and digital tests check combined noise shift phases and the `$6C` TEST-release vector. [Conformance tests](../CopperMod.Sid.Tests/SidConformanceTests.cs) exercise missing, duplicate, nonfinite, silent and outlying segment measurements. The [waveform tests](../CopperMod.Sid.Tests/SidPlayFpWaveformOracleTests.cs) check the 6581 triangle combinations relative to pure-wave levels. |

Release results were 413 passed and one skipped in core, 497 passed and 28 skipped in the full SID suite, three passed in the conformance command tests and eight passed in the pinned reference run. Suites overlap. All 19 external conformance fixtures passed. Regenerating Balanced metrics changed four fixtures (filter sweep, pulse width sweep, combined-wave edges and master volume) with the existing 0.0001 tolerance. Direct VBI now advances the VIC between calls, so later calls no longer encounter DMA according to accumulated routine instruction time.

The [timing contract](SID-timing-contract.md) records the provisional RING sampling phase and model-dependent retention. The [hardware test harness](SID-hardware-evidence.md) accepts either model. No physical package, Pex measurements or real-tune corpus was available for verification.

For the 6581 ReferenceMeasured profile, the 96 kHz triangle+saw, triangle+pulse and ring triangle+pulse levels relative to pure waves were 0.727, 0.713 and 0.707. Unity gains raised the 48 kHz combined-wave edge fixture to 1.996 times the reference. Gains of 0.65 and 0.70 for the two selectors brought that ratio to 1.279 while meeting the isolated waveform bounds. These gains are emulator-derived.

The 48 kHz filter and noise observations remain analog comparison targets. The high-pass open segment measured 2.524 times the reference and noise+triangle measured 0.361. Both have individual regression bounds. Noise+saw measured 0.0097 with a constant raw signal. Its player output must be present above the reference evidence floor, but the ratio depends on coupling transients. The noise fixture also checks sustained noise, TEST reset and release separately. A pass does not establish agreement with a physical specimen.

## Original findings

**Fix routing and playback scheduling first.** A declared SID can lose frequency writes to DigiMAX. Direct PSID playback can leave the CIA and VIC behind the audio clock. Within the chip, the clearest issues are voice-order dependence on the 6581 and stale waveform state on both models. The passing reference tests leave these cases uncovered.

The observations below come from generated fixtures and isolated probes against this checkout. Expected invariants come from the [project timing contract](SID-timing-contract.md), equivalent inputs, the emulated CIA and the [SID format specification](https://github.com/libsidplayfp/readSID/blob/main/SID_file_format.txt). Comparisons with another emulator are identified separately. No silicon measurements were available.

## High priority

### 1. DigiMAX takes the first four registers of a SID at `$DF00`

[`C64Machine.WriteIo`](../CopperMod.Sid/C64Machine.cs#L1718) tries [DigiMAX](../CopperMod.Sid/DigimaxAudio.cs#L35) before the SID map. The parser accepts `$F0` as the second SID address, as allowed by the [v3/v4 address fields](https://github.com/libsidplayfp/readSID/blob/main/SID_file_format.txt#L913-L943). Reads go to the SID. Writes to `$DF00`–`$DF03` go to DigiMAX, losing voice 1 frequency and pulse width and injecting unrelated samples into the mix.

I loaded two PSID v3 fixtures with identical INIT stores relative to their declared second chip. The captured writes were as follows.

| Second SID | SID register writes | DigiMAX writes |
|---|---|---|
| `$D420` | `$00`=`$12`, `$01`=`$34`, `$04`=`$21` | None |
| `$DF00` | `$04`=`$21` | `$00`=`$12`, `$01`=`$34` |

Give an explicit SID placement precedence over automatic DigiMAX detection. Test through the machine with both addresses and retain a control case with no SID at `$DF00`. The existing [multi-chip tests](../CopperMod.Sid.Tests/SidMultiChipTests.cs) operate directly on `SidSystem`, below the conflict.

### 2. Direct PSID playback skips elapsed peripheral clocks and schedules programmed timers early

[`AdvanceSidOnly`](../CopperMod.Sid/C64Machine.cs#L575) advances the CPU cycle count and SID, then assigns the new hardware time without [ticking the CIAs or VIC](../CopperMod.Sid/C64Machine.cs#L1401). A play routine reading a timer or raster position sees only the time spent executing code. DMA timing can also change. This path is used during waits between direct play calls.

Separately, [both CIA interval assignments](../CopperMod.Sid/C64Machine.cs#L471) use the programmed latch directly. The [timer implementation](../CopperMod.Sid/Cia6526.cs#L314) and its [cycle test](../CopperMod.Sid.Tests/Cia6526CycleTests.cs#L6) give a continuous timer a period of latch + 1.

I rendered six ticks of a PAL, CIA-timed PSID at 48 kHz mono. INIT wrote `$FF`, `$03` and `$11` to `$DC04`, `$DC05` and `$DC0E` respectively. PLAY copied `$DC04` to `$D400` and returned.

| SID write cycles | Values copied from Timer A |
|---|---|
| 7, 1030, 2053, 3076, 4099, 5122 | `$F5`, `$E7`, `$D9`, `$CB`, `$BD`, `$AF` |

The writes are 1,023 cycles apart for a 1,024-cycle timer. The counter drops by 14 each time, exactly the length of the three PLAY instructions. At 1,023 cycles per call, a running 1,024-cycle timer would read one count higher on each call. At the intended 1,024 cycles it would repeat the same value.

Advance peripherals over idle intervals without executing extra CPU instructions. Derive the programmed cadence from the timer semantics in both INIT and PLAY. Check elapsed cycles and timer values across multiple calls, including a latch change during PLAY. Rounded frame counts can hide the error.

## Chip and bus correctness

### 3. Ring modulation depends on which 6581 voice is numbered first

In [traced rendering](../CopperMod.Sid/SidChip.cs#L419), [fast rendering](../CopperMod.Sid/SidChip.cs#L485) and [register replay](../CopperMod.Sid/SidChip.cs#L534), voices are evaluated in order 1, 2, 3. [Combined saw selection](../CopperMod.Sid/SidVoice.cs#L458) can clear the live accumulator MSB. [Triangle inversion](../CopperMod.Sid/SidVoice.cs#L761) reads that mutable bit. Only voice 1 sees its source before the source's waveform evaluation.

After reset, set the source frequency to `$FF00`, width to `$800` and control to `$60`. Set the destination control to `$14` at zero frequency. Trace 43 cycles. Both `Balanced` and `ReferenceMeasured` produced these values.

| Source → destination | Source accumulator after cycle 43 | Destination waveform DAC |
|---|---|---|
| 1 → 2 | `$002A55` | `$554` |
| 2 → 3 | `$002A55` | `$554` |
| 3 → 1 | `$002A55` | `$AAA` |

Rotating equivalent voices should preserve the result. Take a consistent snapshot of source MSBs for all destinations. A chip capture would settle which side of pulldown to sample. Test rotation independently of that choice.

### 4. Locked noise can restore an old pulse when waveform selection is cleared

The [zero noise register branch](../CopperMod.Sid/SidVoice.cs#L426) returns zero before [updating the floating DAC](../CopperMod.Sid/SidVoice.cs#L479). It also bypasses the 6581 saw pulldown logic. I reproduced the stale DAC on the 6581 and 8580 in both profiles.

1. Reset the chip. Set voice 3 frequency to `$FFFF`, pulse width to `$FFF` and control to `$C0`. Render 2,048 cycles. The noise register is now zero.
2. Set width to zero. Write `$40`, `$80` and `$00` to `$D412` in succession, rendering five cycles and reading `$D41B` after each write.
3. OSC3 returns **`$FF`, `$00`, `$FF`**. The floating input resurrects the earlier pulse even though noise last drove zero.

Update the held DAC and its output on every driven selection, including locked noise. Check that the last read stays at zero and that combined saw still evaluates feedback.

### 5. A write at the rendered cycle can change earlier register history

[`SidSystem.TryWrite`](../CopperMod.Sid/SidSystem.cs#L187) writes immediately to both chips if the audio cursor has reached the write cycle. The register cursor can still be far behind. Its next replay applies the new value too early.

On a reset system, write `$20` to `$D412` at cycle 0, advance audio to 100, write `$10` to `$D40F` at 100 and read `$D41B` at 102. Advance audio to 102 and compare its OSC3 latch. On both models **register replay returned `$5B` and audio returned `$55`**. By the project convention only clocks 101 and 102 can use the new frequency.

Bring the register cursor through the write cycle before forwarding the write, or queue it separately for that cursor. Test with and without intermediate reads and pending-write compaction. This is a demonstrated internal API error. Its frequency in normal CPU playback is unknown.

### 6. The INIT to PLAY clock reset loses the CPU bus value and its age

[`C64Machine.Reset`](../CopperMod.Sid/C64Machine.cs#L235) changes the time origin after INIT. [`SidSystem.ResetClock`](../CopperMod.Sid/SidSystem.cs#L145) copies the audio chip's bus over the CPU-visible bus, including [absolute timestamps](../CopperMod.Sid/SidChip.cs#L197). Only the register chip saw the CPU reads.

* In a CIA-timed PSID, INIT wrote `$42` to `$D400` and read POTX (`$D419`), which drives `$FF`. The first PLAY copied `$D400` to `$D401`. It stored **`$42`** instead of `$FF`.
* On both models, write `$42` at cycle 10,000, advance to 20,000, call `ResetClock` and read a write-only register at new cycle 1. The value returns as `$42` despite exceeding the project's 8,192-cycle retention period.

Consume remaining bus writes, preserve CPU read effects and rebase remaining charge when changing the time origin. The bug is independent of how the retention constant is calibrated.

### 7. Cycle tracing changes audio when the CPU reads ahead

[`TryRead`](../CopperMod.Sid/SidSystem.cs#L216) advances the audio cursor to a future read only when tracing. The CPU [finishes whole instructions](../CopperMod.Sid/C64Machine.cs#L519) and can read beyond a sample target. [`RenderSample`](../CopperMod.Sid/SidSystem.cs#L262) then uses the newer FIR history.

I rendered one PAL MOS8580 CIA tick at 48 kHz mono, default profile. INIT set voice 3 frequency high to `$80`, control to `$21`, SR to `$F0` and volume to `$0F`. PLAY executed `LDX #0`, then `LDA $D41B / DEX / BNE` back to the read, then `RTS`. Enabling `SidCycleTrace` changed **26 of 800 samples**, with a maximum absolute difference of 0.00061217. In a direct probe on both chips, reading at 3004 after advancing to 3000 left the traced renderer three cycles ahead of sample 3001.

Capture traces as audio reaches each clock or use independent diagnostic state. Require sample equality for polling routines with tracing on and off.

## Format compatibility

Three generated inputs exposed additional playback gaps against the [header rules](https://github.com/libsidplayfp/readSID/blob/main/SID_file_format.txt#L85-L173) and [speed rules](https://github.com/libsidplayfp/readSID/blob/main/SID_file_format.txt#L217-L249).

| Input | Observed | Correction |
|---|---|---|
| RSID v4, valid v2-style RAM entry at `$1000`, extra chips `$42` and `$44` | [Version check](../CopperMod.Sid/SidParser.cs#L43) rejects it before the existing v4 chip decoder | Admit v4 and test all three placements. Version 5 has a different layout and was outside this audit. |
| Non-BASIC RSID v2 with embedded load `$1000`, INIT `$0000` and RTS at `$1000` | [Address validation](../CopperMod.Sid/SidParser.cs#L337) rejects zero | Resolve the effective entry before RAM validation. Keep BASIC rules separate. |
| PSID v2, flags `$26`, speed `$00000001`, subtune 33 | [Song](../CopperMod.Sid/SidSong.cs#L388) and [machine](../CopperMod.Sid/C64Machine.cs#L1782) clamp to bit 31, selecting VBI | Use bit 0 here. Share the decoding logic. Repeat the 32 bits for v1 and PlaySID-specific tunes, retain clamping for standard v2+ tunes. |

## Reference evidence and limits

| Release run | Passed | Skipped | Failed |
|---|---:|---:|---:|
| `dotnet test CopperMod.Sid.Core.Tests -c Release` | 379 | 1 | 0 |
| `dotnet test CopperMod.Sid.Tests -c Release` | 455 | 28 | 0 |
| [Pinned sidplayfp script](../scripts/test-sid-reference.ps1) | 8 | 0 | 0 |

The suites share tests. The last row reruns eight skipped integration tests with external evidence enabled. The remaining coverage gaps are the cycle-indexed hardware package, Pex tables and captures, and real-tune corpus tests. The hardware harness currently [selects the 6581](../CopperMod.Sid.Core.Tests/HardwareDigitalEvidenceTests.cs#L50). This review did not certify 8580 hardware behavior, analog calibration, or general C64 compatibility.

The script verified sidplayfp 3.0.2-ucrt64 (bundled libsidplayfp 3.0.1), executable SHA-256 `a08d4f24a4baab726b49ea41d7e0b33026d856d2fe687879054b653da0506e35`. Settings were reSIDfp, forced PAL and model, zero startup delay, average combined waveforms, filter on with default 0.5 curves, DigiBoost off, mono float WAV, first subtune, one SID and no voice mutes. CopperMod used its own gain, auto filter, windowed-sinc resampler and C64 output stage for player comparisons. These stages differ between engines.

* **96 kHz generated waveforms.** With `ReferenceMeasured`, fitted triangle, saw and pulse correlations were 0.998, 0.977 and 0.985 on 6581 and 0.992, 0.979 and 0.987 on 8580. The [test](../CopperMod.Sid.Tests/SidPlayFpWaveformOracleTests.cs#L1938) searches up to ±25 ms per segment and normalizes 8580 levels. It cannot establish cycle alignment. On 6581 the triangle+saw AC ratio was 0.085 versus 0.274 for triangle alone. A correlation-only check misses that relative gain difference.
* **48 kHz conformance.** All 19 PAL 6581 fixtures passed with `ReferenceMeasured`. The filter sweep's overall player/reference AC RMS ratio was 1.428. Its `hp-res08-open` segment reached 2.506. The noise fixture averaged 0.990 while `noise-triangle` measured 0.361 and `noise-saw` 0.0097. The raw candidate was constant in the latter window, so output coupling and preceding transitions matter. These are comparison targets, insufficient grounds for a gain change.
* **Validation gap.** The [filter response calculation](../CopperMod.Tools/SidConformance.cs#L344) excludes silent candidate segments even when the reference exceeds its evidence floor. Fail such rows explicitly and check expected segment coverage. The [noise fixture](../CopperMod.Sid.Tests/ConformanceFixtures/manifest.json#L161) gates only the aggregate level. Add separate checks for sustained output and transitions.
* **Combined noise and TEST.** The pinned [libresidfp source](https://github.com/libsidplayfp/libresidfp/blob/02566f917539b552e2e0a4f28f3dfa0d8b64b3a0/src/WaveformGenerator.cpp#L250-L311) can feed the previous combined output into the shift latch on TEST release. [CopperMod](../CopperMod.Sid/SidVoice.cs#L682) shifts the held register and skips writeback during TEST and shift phase 1. With voice 3 initially stopped, render five clocks at `$98`, five at `$90`, then eleven at `$80` with frequency `$FFFF`. Both models and profiles returned OSC3 `$FC`. Applying the reference source’s pre-shift writeback to the same seed gives `$6C`. In CopperMod’s bit order, clearing the eight driven taps before the TEST shift gives `$6BB5DA`, the shift gives `$576BB4`, and the still-selected zero triangle clears the taps again to `$432190`. One ordinary shift yields `$064320`, whose DAC high byte is `$6C`. This is a source-derived comparison, pending cycle-indexed measurement.
* **Bus retention.** CopperMod uses the same [8,192 clocks](../CopperMod.Sid/SidChip.cs#L8) for both chips. The [reference source](https://github.com/libsidplayfp/libresidfp/blob/02566f917539b552e2e0a4f28f3dfa0d8b64b3a0/src/SID.cpp#L119-L138) uses `$1D00` and `$A2000` respectively. Measure model-dependent retention separately from the reset bug.

The most useful next hardware captures would rotate the 6581 RING pair, exercise combined noise at TEST release, and record OSC3 through the locked-noise to floating transition. Preserve cycle indices and the initialization sequence in each case.
