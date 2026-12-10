# Copper68k consumer migration — overlap stage

The standalone CPU source is [ilehtoranta/Copper68k](https://github.com/ilehtoranta/Copper68k).
CopperMod consumers now pin the existing `Copper68k` NuGet package to exactly
1.5.33. This matches the CPU source at the migration baseline. No new package
publication is needed to review this boundary change.

CPU source, CPU tests, benchmarks and existing solution entries remain in this
repository for the overlap stage. CPU tests still test that source; consumer
tests exercise the package. Do not mix package and source CPU references within
one consumer graph. Future CPU fixes should be coordinated with the standalone
repository, then adopted through a separately approved package version update.

The current CPU publishing workflow remains unchanged in this PR. Retiring it
and removing the duplicated CPU source require a later reviewed cutover after
standalone CI and consumer integration verification. Existing published versions,
tags, licenses and release assets remain unchanged.

Validation: restore/build the consumers and run the existing AHX, graphics,
archive and bootstrap CI gates using the pinned CopperStart firmware source.
The standalone repository owns CPU/JIT, synthetic coverage, benchmark and NuGet
content/API compatibility checks. Optional ROM/media coverage is separate.
