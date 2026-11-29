/*
 * Copyright (C) 2026 Ilkka Lehtoranta
 * SPDX-License-Identifier: MIT
 */

using System;
using System.Runtime.CompilerServices;

namespace Copper68k
{
    /// <summary>
    /// Allows a 68EC020 bus to handle operands that cross the 24-bit address boundary.
    /// The bus must wrap each physical transfer while preserving its port's lane grouping.
    /// </summary>
    public interface IM68EC020WrappingBus : IM68kBus
    {
        /// <summary>Whether this bus handles wrapped word and longword operands.</summary>
        bool WrapsM68EC020Operands { get; }
    }

    internal class M68EC020AddressMaskedBus : IM68kModuleAccessBus,
        IM68kBus, IM68kFunctionCodeBus,
        IM68kFastMemoryBus,
        IM68kPhysicalAddressMap
    {
        private const uint AddressMask = 0x00FF_FFFFu;
        private readonly IM68kBus _bus;
        private readonly bool _wrapsOperands;
        private readonly IM68kCodeReader? _codeReader;
        private readonly IM68kFastMemoryBus? _fastMemoryBus;
        private readonly IM68kPhysicalAddressMap? _physicalAddressMap;
        public byte? AlternateFunctionCode
        {
            get => (_bus as IM68kFunctionCodeBus)?.AlternateFunctionCode;
            set { if (_bus is IM68kFunctionCodeBus fcBus) fcBus.AlternateFunctionCode = value; }
        }

        internal bool HasPhysicalAddressMap => _physicalAddressMap is not null;

        internal M68EC020AddressMaskedBus(IM68kBus bus)
        {
            _bus = bus ?? throw new ArgumentNullException(nameof(bus));
            _wrapsOperands = bus is IM68EC020WrappingBus { WrapsM68EC020Operands: true };
            _codeReader = bus as IM68kCodeReader;
            _fastMemoryBus = bus as IM68kFastMemoryBus;
            _physicalAddressMap = bus as IM68kPhysicalAddressMap;
        }

        bool IM68kModuleAccessBus.TryReadModuleByte(uint address, out byte value)
        {
            if (_bus is IM68kModuleAccessBus module) return module.TryReadModuleByte(address, out value);
            value = 0; return false;
        }
        bool IM68kModuleAccessBus.TryWriteModuleByte(uint address, byte value)
            => _bus is IM68kModuleAccessBus module && module.TryWriteModuleByte(address, value);
        bool IM68kModuleAccessBus.TryWriteModuleLong(uint address, uint value)
            => _bus is IM68kModuleAccessBus module && module.TryWriteModuleLong(address, value);

        internal static M68EC020AddressMaskedBus Create(IM68kBus bus)
            => bus is IM68kCodeReader ? new CodeReadableBus(bus) : new M68EC020AddressMaskedBus(bus);

        // A wrapper must not invent optional host capabilities. In particular,
        // cache line capture must use the normal timed path for IM68kBus-only hosts.
        private sealed class CodeReadableBus(IM68kBus bus) : M68EC020AddressMaskedBus(bus), IM68kCodeReader;

        public byte ReadByte(uint address, ref long cycle, M68kBusAccessKind accessKind)
            => _bus.ReadByte(Mask(address), ref cycle, accessKind);

        public ushort ReadWord(uint address, ref long cycle, M68kBusAccessKind accessKind)
        {
            var physical = Mask(address);
            if (physical != AddressMask || _wrapsOperands) return _bus.ReadWord(physical, ref cycle, accessKind);
            var high = _bus.ReadByte(physical, ref cycle, accessKind);
            return (ushort)((high << 8) | _bus.ReadByte(0, ref cycle, accessKind));
        }

        public uint ReadLong(uint address, ref long cycle, M68kBusAccessKind accessKind)
        {
            var physical = Mask(address);
            if (physical <= AddressMask - 3 || _wrapsOperands) return _bus.ReadLong(physical, ref cycle, accessKind);
            var high = ReadWord(physical, ref cycle, accessKind);
            return ((uint)high << 16) | ReadWord(unchecked(physical + 2), ref cycle, accessKind);
        }

        public void WriteByte(uint address, byte value, ref long cycle, M68kBusAccessKind accessKind)
            => _bus.WriteByte(Mask(address), value, ref cycle, accessKind);

        public void WriteWord(uint address, ushort value, ref long cycle, M68kBusAccessKind accessKind)
        {
            var physical = Mask(address);
            if (physical != AddressMask || _wrapsOperands) { _bus.WriteWord(physical, value, ref cycle, accessKind); return; }
            _bus.WriteByte(physical, (byte)(value >> 8), ref cycle, accessKind);
            _bus.WriteByte(0, (byte)value, ref cycle, accessKind);
        }

        public void WriteLong(uint address, uint value, ref long cycle, M68kBusAccessKind accessKind)
        {
            var physical = Mask(address);
            if (physical <= AddressMask - 3 || _wrapsOperands) { _bus.WriteLong(physical, value, ref cycle, accessKind); return; }
            WriteWord(physical, (ushort)(value >> 16), ref cycle, accessKind);
            WriteWord(unchecked(physical + 2), (ushort)value, ref cycle, accessKind);
        }

        public bool HasHostGateway(uint address) => _bus.HasHostGateway(Mask(address));

        public bool TryInvokeHostGateway(uint instructionProgramCounter, uint token, M68kCpuState state)
            => _bus.TryInvokeHostGateway(Mask(instructionProgramCounter), token, state);

        public M68kHostGatewayInvocation InvokeHostGateway(uint instructionProgramCounter, uint token, M68kCpuState state)
            => _bus.InvokeHostGateway(Mask(instructionProgramCounter), token, state);

        public void ResetExternalDevices(long cycle) => _bus.ResetExternalDevices(cycle);

        public ushort ReadHostWord(uint address)
            => _codeReader is not null
                ? _codeReader.ReadHostWord(Mask(address))
                : throw new InvalidOperationException("The wrapped 68EC020 bus does not provide host code reads.");

        public bool TryReadFastByte(uint address, M68kBusAccessKind accessKind, out byte value)
            => _fastMemoryBus?.TryReadFastByte(Mask(address), accessKind, out value) ?? ReturnFalse(out value);

        public bool TryReadFastWord(uint address, M68kBusAccessKind accessKind, out ushort value)
            => Mask(address) < AddressMask && _fastMemoryBus is not null
                ? _fastMemoryBus.TryReadFastWord(Mask(address), accessKind, out value) : ReturnFalse(out value);

        public bool TryReadFastLong(uint address, M68kBusAccessKind accessKind, out uint value)
            => Mask(address) <= AddressMask - 3 && _fastMemoryBus is not null
                ? _fastMemoryBus.TryReadFastLong(Mask(address), accessKind, out value) : ReturnFalse(out value);

        public bool TryWriteFastByte(uint address, byte value, M68kBusAccessKind accessKind)
            => _fastMemoryBus?.TryWriteFastByte(Mask(address), value, accessKind) ?? false;

        public bool TryWriteFastWord(uint address, ushort value, M68kBusAccessKind accessKind)
            => Mask(address) < AddressMask && (_fastMemoryBus?.TryWriteFastWord(Mask(address), value, accessKind) ?? false);

        public bool TryWriteFastLong(uint address, uint value, M68kBusAccessKind accessKind)
            => Mask(address) <= AddressMask - 3 && (_fastMemoryBus?.TryWriteFastLong(Mask(address), value, accessKind) ?? false);

        public bool IsCpuPhysicalAddressMapped(uint address, int byteCount, M68kBusAccessKind accessKind)
        {
            if (_physicalAddressMap is not { } map) return false;
            var physical = Mask(address);
            var firstSpan = (int)(AddressMask - physical + 1);
            if (byteCount <= firstSpan)
                return map.IsCpuPhysicalAddressMapped(physical, byteCount, accessKind);
            // The host map uses full physical addresses. Match the existing
            // timed-bus wrapping without asking about fictitious bytes above
            // the EC020's address space. These are predicates, not bus cycles.
            var remaining = byteCount;
            while (remaining > 0)
            {
                var count = Math.Min(remaining, (int)(AddressMask - physical + 1));
                if (!map.IsCpuPhysicalAddressMapped(physical, count, accessKind)) return false;
                remaining -= count;
                physical = 0;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint Mask(uint address) => address & AddressMask;

        private static bool ReturnFalse<T>(out T value)
        {
            value = default!;
            return false;
        }
    }

    internal sealed class M68EC020Interpreter : M68kAdvancedTimingInterpreter
    {
        public M68EC020Interpreter(IM68kBus bus)
            : this(bus, M68020CpuProfile.OcsAccelerator14Mhz)
        {
        }

        internal M68EC020Interpreter(IM68kBus bus, M68020CpuProfile profile)
            : base(M68EC020AddressMaskedBus.Create(bus), profile, new M68kCpuState(), opcodeKinds: M68020OpcodeDispatchTable.M68020Kinds)
        {
        }
    }
}
