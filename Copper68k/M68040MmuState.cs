using System;

namespace Copper68k;

// Shared 040/060 three-level paging. Cache placement is a bounded host policy;
// descriptor layouts and permission checks follow MC68040UM/MC68060UM.
internal sealed class M68040MmuState
{
    private struct Entry
    {
        internal ulong Key;
        internal uint Descriptor;
        internal bool Valid, UpperWriteProtected;
    }
    private readonly Entry[] _atc = new Entry[128];
    private uint _tc, _srp, _urp, _itt0, _itt1, _dtt0, _dtt1;
    public uint TranslationControl { get => _tc; set => Set(ref _tc, value & 0xFFFF); }
    public uint SupervisorRootPointer { get => _srp; set => Set(ref _srp, value & 0xFFFFFE00); }
    public uint UserRootPointer { get => _urp; set => Set(ref _urp, value & 0xFFFFFE00); }
    public uint InstructionTransparentTranslation0 { get => _itt0; set => Set(ref _itt0, value); }
    public uint InstructionTransparentTranslation1 { get => _itt1; set => Set(ref _itt1, value); }
    public uint DataTransparentTranslation0 { get => _dtt0; set => Set(ref _dtt0, value); }
    public uint DataTransparentTranslation1 { get => _dtt1; set => Set(ref _dtt1, value); }
    public uint Status { get; set; }
    public bool BypassTranslation { get; set; }
    public uint Generation { get; private set; }
    public bool Enabled => (_tc & 0x8000) != 0;
    private const uint DefaultWriteProtect = 0x20; // MC68060 TCR.DWO, masked by MC68040 MOVEC.
    internal bool DirectIdentityAccessEnabled => BypassTranslation ||
        ((_tc & (0x8000 | DefaultWriteProtect)) == 0 && !HasTransparentTranslation);
    internal bool CanSplitAtPageBoundary => !BypassTranslation && (Enabled || HasTransparentTranslation);
    internal bool CanGuardIdentityAtc => Enabled && !HasTransparentTranslation;
    private bool HasTransparentTranslation => ((_itt0 | _itt1 | _dtt0 | _dtt1) & 0x8000) != 0;
    internal uint OffsetMask => (_tc & 0x4000) != 0 ? 0x1FFFu : 0xFFFu;

    private void Set(ref uint field, uint value)
    {
        if (field == value) return;
        // MOVEC changes the translation context, but software must PFLUSH the
        // ATCs. In particular, replacing SRP/URP does not evict old entries.
        field = value; Generation++;
    }
    public void Reset()
    {
        _tc = _srp = _urp = _itt0 = _itt1 = _dtt0 = _dtt1 = Status = 0;
        BypassTranslation = false; Generation = 0; Flush();
    }
    public void Flush() { Array.Clear(_atc); Generation++; }
    internal void Flush(uint? address, bool supervisor, bool includeGlobal)
    {
        Generation++;
        var mask = OffsetMask;
        for (var i = 0; i < _atc.Length; i++)
            if (_atc[i].Valid && (includeGlobal || (_atc[i].Descriptor & 0x400) == 0) &&
                (address is null || ((_atc[i].Key >> 2) == (address.Value & ~mask) &&
                    (_atc[i].Key & 1) == (supervisor ? 1ul : 0ul)))) _atc[i].Valid = false;
    }

    internal bool CanBypassTranslation(uint address, M68kBusAccessKind kind, bool write, bool supervisor)
    {
        if (BypassTranslation) return true;
        if (TryTransparent(address, kind, supervisor, out var attributes)) return !write || (attributes & 4) == 0;
        return !Enabled && (!write || (_tc & DefaultWriteProtect) == 0);
    }

    // A hit with U/M already set has no timed table traffic or descriptor writes.
    // The logical bus splits accesses at 4 KiB boundaries even with 8 KiB pages.
    internal bool HasReadyIdentityAtcRange(uint address, int byteCount, M68kBusAccessKind kind, bool supervisor)
    {
        if ((address & 0xFFF) + (uint)byteCount > 0x1000)
            return false;

        var mask = OffsetMask;
        var page = address & ~mask;
        var instruction = kind == M68kBusAccessKind.CpuInstructionFetch;
        var write = kind == M68kBusAccessKind.CpuDataWrite;
        ref var entry = ref GetAtcEntry(page, mask, instruction);
        var required = write ? 0x19u : 0x09u;
        return entry.Valid && entry.Key == GetAtcKey(page, instruction, supervisor) &&
            (entry.Descriptor & ~mask) == page &&
            (entry.Descriptor & required) == required &&
            (supervisor || (entry.Descriptor & 0x80) == 0) &&
            (!write || (!entry.UpperWriteProtected && (entry.Descriptor & 4) == 0));
    }

    private static ulong GetAtcKey(uint page, bool instruction, bool supervisor)
        => ((ulong)page << 2) | (instruction ? 2ul : 0ul) | (supervisor ? 1ul : 0ul);

    private ref Entry GetAtcEntry(uint page, uint mask, bool instruction)
        => ref _atc[((page >> (mask == 0xFFF ? 12 : 13)) & 63) + (instruction ? 64 : 0)];

    public bool TryTranslate(uint address, M68kBusAccessKind kind, bool write, bool supervisor,
        Func<uint, uint> read, out uint physical, out M68040MmuFault fault, Action<uint, uint>? store = null,
        bool isM68060 = false, bool probe = false)
        => TryTranslate(address, kind, write, supervisor, read, out physical, out _, out fault, store, isM68060, probe);

    public bool TryTranslate(uint address, M68kBusAccessKind kind, bool write, bool supervisor,
        Func<uint, uint> read, out uint physical, out uint attributes, out M68040MmuFault fault,
        Action<uint, uint>? store, bool isM68060, bool probe = false)
    {
        physical = address;
        attributes = 0;
        fault = default;
        if (BypassTranslation) return true;
        if (TryTransparent(address, kind, supervisor, out var transparent))
        {
            if (write && (transparent & 4) != 0)
                return Fail(address, kind, write, 4, out fault, 0x100 | M68040MmuFault.TransparentTranslationHit);
            attributes = transparent;
            return true;
        }
        if (!Enabled)
        {
            if (isM68060 && write && (_tc & DefaultWriteProtect) != 0)
                return Fail(address, kind, write, 4, out fault, 0x100);
            attributes = (uint)DefaultDataCacheMode << 5;
            return true;
        }
        var mask = OffsetMask;
        var page = address & ~mask;
        var instruction = kind == M68kBusAccessKind.CpuInstructionFetch;
        var key = GetAtcKey(page, instruction, supervisor);
        ref var cached = ref GetAtcEntry(page, mask, instruction);
        bool hit = cached.Valid && cached.Key == key;
        if (hit)
        {
            if (!supervisor && (cached.Descriptor & 0x80) != 0)
                return Fail(address, kind, write, 0x80, out fault, 0x200);
            if (write && (cached.UpperWriteProtected || (cached.Descriptor & 4) != 0))
                return Fail(address, kind, write, 4, out fault, 0x100);

            if (!write || (cached.Descriptor & 0x10) != 0)
            {
                physical = (cached.Descriptor & ~mask) | (address & mask);
                attributes = cached.Descriptor;
                return true;
            }
        }

        bool lockedDescriptorUpdate = false;
        // The first write after a read traverses the tables to set M.
        try
        {
            var rootAddress = (supervisor ? _srp : _urp) + ((address >> 25) * 4);
            var root = read(rootAddress);
            if ((root & 2) == 0) return Fail(address, kind, write, 0, out fault, 0x2000);
            var pointerAddress = (root & 0xFFFFFE00) + (((address >> 18) & 127) * 4);
            var pointer = read(pointerAddress);
            if ((root & 8) == 0 && store is not null) store(rootAddress, root | 8);
            if ((pointer & 2) == 0) return Fail(address, kind, write, 0, out fault, 0x1000);
            var upperWriteProtected = ((root | pointer) & 4) != 0;
            var pageShift = mask == 0xFFF ? 12 : 13;
            var pageCountMask = mask == 0xFFF ? 63u : 31u;
            var tableMask = mask == 0xFFF ? 0xFFFFFF00u : 0xFFFFFF80u;
            var descriptorAddress = (pointer & tableMask) + (((address >> pageShift) & pageCountMask) * 4);
            var descriptor = read(descriptorAddress);
            if ((pointer & 8) == 0 && store is not null) store(pointerAddress, pointer | 8);
            if ((descriptor & 3) == 2)
            {
                descriptorAddress = descriptor & 0xFFFFFFFC;
                descriptor = read(descriptorAddress);
                if ((descriptor & 3) == 2) return Fail(address, kind, write, 0, out fault, 0x800);
            }
            if ((descriptor & 1) == 0) return Fail(address, kind, write, 0, out fault, 0x400);
            bool supervisorViolation = !supervisor && (descriptor & 0x80) != 0;
            if (supervisorViolation && !probe)
                return Fail(address, kind, write, 0x80, out fault, 0x200);
            bool writeProtected = write && (supervisorViolation || upperWriteProtected || (descriptor & 4) != 0);
            if (store is not null && (!writeProtected || !isM68060))
            {
                const uint used = 8;
                const uint modified = 0x10;
                uint required = write && !writeProtected ? used | modified : used;
                if ((descriptor & required) != required)
                {
                    // MC68040UM Table 3-1 / MC68060UM Table 4-1. The locked
                    // update re-reads the longword before setting U in memory.
                    lockedDescriptorUpdate = !write || (!isM68060 && (writeProtected || (descriptor & modified) != 0));
                    uint current = lockedDescriptorUpdate ? read(descriptorAddress) : descriptor;
                    store(descriptorAddress, current | required);
                    lockedDescriptorUpdate = false;
                    descriptor |= required;
                }
            }
            if (writeProtected && !probe) return Fail(address, kind, write, 4, out fault, 0x100);
            // A debugger/compiler peek must not install an ATC entry: the real
            // access still has to perform timed table reads and U/M writes.
            // TC.NAI/NAD freeze allocation on a miss. An existing hit can
            // still update its translation and M bit on the first write.
            uint noAllocate = instruction ? 0x1000u : 0x2000u;
            if (store is not null && (hit || !isM68060 || (_tc & noAllocate) == 0))
                cached = new Entry { Key = key, Descriptor = descriptor,
                    UpperWriteProtected = upperWriteProtected, Valid = true };
            physical = (descriptor & ~mask) | (address & mask);
            attributes = descriptor;
            return true;
        }
        catch (Exception ex) when (ex is M68kEmulationException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            // MC68060UM 8.4.4.3 includes locked table search transfers in LK.
            // Keep the original operation's read/write classification.
            uint reason = 0x80;
            if (isM68060 && lockedDescriptorUpdate)
                reason |= M68040MmuFault.M68060LockedTransfer;
            return Fail(address, kind, write, 0x800, out fault, reason);
        }
    }

    public void Probe(uint address, M68kBusAccessKind kind, bool write, bool supervisor,
        Func<uint, uint> read, Action<uint, uint> store)
    {
        // PTEST explicitly replaces the matching ATC entry.
        var key = ((ulong)(address & ~OffsetMask) << 2) |
            (kind == M68kBusAccessKind.CpuInstructionFetch ? 2ul : 0ul) | (supervisor ? 1ul : 0ul);
        Generation++;
        for (var i = 0; i < _atc.Length; i++)
            if (_atc[i].Valid && _atc[i].Key == key) _atc[i].Valid = false;
        if (TryTransparent(address, kind, supervisor, out _))
        {
            Status = 3; // T | R
            return;
        }

        // Without translation there is no descriptor result to report.
        Status = 0;
        if (!Enabled || BypassTranslation)
            return;

        if (TryTranslate(address, kind, write, supervisor, read, out var physical, out var fault, store, probe: true))
        {
            var mask = OffsetMask;
            var entry = GetAtcEntry(address & ~mask, mask, kind == M68kBusAccessKind.CpuInstructionFetch);
            Status = (physical & ~mask) | 1u | (entry.Descriptor & 0x7F4) |
                (entry.UpperWriteProtected ? 4u : 0u);
        }
        else if (fault.FaultReason == 0x80)
        {
            Status = 0x800; // B only on a table search transfer error.
        }
    }

    private static bool Fail(uint address, M68kBusAccessKind kind, bool write, uint status, out M68040MmuFault fault, uint reason = 0x100)
    { fault = new(address, kind, write, status, FaultReason: reason); return false; }
    internal byte DefaultDataCacheMode => (byte)((_tc >> 8) & 3); // MC68060 TCR.DCO.

    internal bool TryTransparent(uint address, M68kBusAccessKind kind, bool supervisor, out uint attributes)
    {
        var instruction = kind == M68kBusAccessKind.CpuInstructionFetch;
        var first = instruction ? _itt0 : _dtt0; var second = instruction ? _itt1 : _dtt1;
        if (Matches(address, first, supervisor)) { attributes = first; return true; }
        if (Matches(address, second, supervisor)) { attributes = second; return true; }
        attributes = 0; return false;
    }
    private static bool Matches(uint address, uint register, bool supervisor)
    {
        if ((register & 0x8000) == 0) return false;
        var s = (register >> 13) & 3;
        if (s < 2 && (s == 1) != supervisor) return false;
        var mask = (register >> 16) & 255;
        return (((address >> 24) ^ (register >> 24)) & ~mask) == 0;
    }
}
