# Copper68k in CopperMod

CopperMod consumes [Copper68k 1.5.34](https://www.nuget.org/packages/Copper68k/1.5.34)
through exact NuGet references. A CopperMod build needs no Copper68k checkout.
Keep the direct package references at the same version when upgrading.

## Development and releases

Make CPU and JIT changes in [Copper68k](https://github.com/ilehtoranta/Copper68k).
That repository owns the CPU tests, synthetic coverage, reference tools,
benchmarks, packaging and releases. See its [build instructions](https://github.com/ilehtoranta/Copper68k#build-and-verify).

CopperMod owns Amiga bus and playback integration. Its CI uses the pinned
CopperStart firmware layouts for AHX, graphics, archive and bootstrap checks.
CopperFloat remains a separate project in CopperMod.

## History

The [extraction manifest](https://github.com/ilehtoranta/Copper68k/blob/main/docs/migration/extraction-origin.json)
records the paths and tags imported from [CopperMod at d9796fad](https://github.com/ilehtoranta/CopperMod/tree/d9796fad82c6301e67a60cf1a5b5f5d484efdcda).
Consumers initially pinned 1.5.33 and then adopted 1.5.34, the first standalone
release. The original CopperMod tags and release assets remain available.

Five CPU changes landed in CopperMod after extraction. The MC68010 refill
and MC68000 interrupt fixes were [merged into Copper68k](https://github.com/ilehtoranta/Copper68k/pull/5).
The three EC020 fetch ordering changes and their regression cases are
[preserved for review](https://github.com/ilehtoranta/Copper68k/compare/b7654b73728a546fd251dbc80f6cc971d8bd1fab...a7c0acf77bedcd74a6f25ff2066366ef3a2c2c34).
Retiring the local CPU projects does not change the version used by CopperMod.
