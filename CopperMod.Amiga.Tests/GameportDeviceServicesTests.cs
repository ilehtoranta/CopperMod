using Amiga;
using Copper68k;
using CopperMod.Amiga;
using CopperMod.Amiga.Bus;
using CopperMod.Amiga.CopperStart.Devices.Gameport;

namespace CopperMod.Amiga.Tests;

public sealed class GameportDeviceServicesTests
{
    private const uint EventSize = InputEvent.Size;
    private const uint ExecBase = 0x3000, Device = 0x3500, Name = 0x3600, Request = 0x3800, Data = 0x3900;

    [Fact]
    public void RomGameportReadsHardwareMouseCountersAndCompletesPendingRead()
    {
        var bus = new Machine(MachineOptions.ForProfile(MachineProfile.A500Pal512KBoot).WithLiveAgnusDma(false)).Bus;
        InitializeDevice(bus);
        var replies = new List<uint>();
        using var service = new GameportDeviceServices(bus, HostDeviceTestMemory.Create(bus, ExecBase), replies.Add);
        Assert.True(service.TryInstall(ExecBase));
        Assert.True(bus.HasHostGateway(Device - 30));

        var state = new M68kCpuState { Cycles = 10 };
        state.A[1] = Request; state.D[0] = 0;
        Assert.True(Invoke(bus, Device - 6, state));
        Assert.Equal(Device, bus.ReadLong(Request + 0x14));

        bus.WriteByte(Data, 1, 10); bus.WriteWord(Request + 0x1C, 11); bus.WriteLong(Request + 0x28, Data); bus.WriteLong(Request + 0x24, 1); bus.WriteByte(Request + 0x1E, 0, 10);
        Assert.True(Invoke(bus, Device - 30, state));
        Assert.Equal((byte)1, service.ControllerType(0));
        bus.WriteByte(Data, 0, 10); bus.WriteWord(Request + 0x1C, 10);
        Assert.True(Invoke(bus, Device - 30, state));
        Assert.Equal((byte)1, bus.ReadByte(Data));

        // io_Length is the buffer capacity. Only the packed event counts toward io_Actual.
        bus.WriteWord(Data + EventSize, 0xA55A);
        replies.Clear();
        BeginRead(bus, state, EventSize + 2);
        Assert.Empty(replies);
        bus.MoveGamePortMouse(0, 3, -2);
        state.Cycles = 20; service.ProcessPending(state);
        Assert.Equal((byte)2, bus.ReadByte(Data + 4));
        Assert.Equal((ushort)0x00FF, bus.ReadWord(Data + 6));
        Assert.Equal((ushort)3, bus.ReadWord(Data + 0x0A));
        Assert.Equal(unchecked((ushort)-2), bus.ReadWord(Data + 0x0C));
        Assert.Equal(EventSize, bus.ReadLong(Request + ExecLayout.IOStdReq.Actual));
        Assert.Equal(0u, bus.ReadLong(Data + InputEventLayout.NextEvent));
        Assert.Equal((ushort)0xA55A, bus.ReadWord(Data + EventSize));
        Assert.Equal(new[] { Request }, replies);

        replies.Clear();
        BeginRead(bus, state);
        bus.GamePort0FirePressed = true;
        state.Cycles = 30; service.ProcessPending(state);
        Assert.Equal(EventSize, bus.ReadLong(Request + ExecLayout.IOStdReq.Actual));
        Assert.Equal((ushort)0x0068, bus.ReadWord(Data + 6));
        Assert.NotEqual(0, bus.ReadWord(Data + 8) & 0x4000);
        Assert.Equal(new[] { Request }, replies);

        // CMD_CLEAR discards sampled input and reports no transferred bytes.
        bus.MoveGamePortMouse(0, 4, 0);
        state.Cycles = 31; service.ProcessPending(state);
        bus.WriteWord(Request + 0x1C, 5); bus.WriteByte(Request + 0x1E, 0, 31);
        Assert.True(Invoke(bus, Device - 30, state));
        Assert.Equal(0u, bus.ReadLong(Request + 0x20));

        // Aborting an active read completes and replies exactly once.
        replies.Clear();
        BeginRead(bus, state);
        Assert.True(Invoke(bus, Device - 36, state));
        Assert.Equal(0u, bus.ReadLong(Request + ExecLayout.IOStdReq.Actual));
        Assert.Equal((byte)0xFE, bus.ReadByte(Request + 0x1F));
        Assert.Equal(new[] { Request }, replies);

        replies.Clear();
        bus.ClearMemory(Data, 8); bus.WriteByte(Data + 3, 1, state.Cycles); bus.WriteWord(Request + 0x1C, 13); bus.WriteLong(Request + 0x28, Data); bus.WriteLong(Request + 0x24, 8);
        Assert.True(Invoke(bus, Device - 30, state));
        replies.Clear();
        BeginRead(bus, state);
        state.Cycles = service.GetNextDeadline(state.Cycles, long.MaxValue); service.ProcessPending(state);
        Assert.Equal((ushort)0x00FF, bus.ReadWord(Data + 6));
        Assert.Equal(new[] { Request }, replies);
    }

    [Fact]
    public void QueuedMouseEventsUsePackedOffsetsAndTerminateTheChain()
    {
        var bus = new Machine(MachineOptions.ForProfile(MachineProfile.A500Pal512KBoot).WithLiveAgnusDma(false)).Bus;
        InitializeDevice(bus);
        var replies = new List<uint>();
        using var service = new GameportDeviceServices(bus, HostDeviceTestMemory.Create(bus, ExecBase), replies.Add);
        Assert.True(service.TryInstall(ExecBase));
        var state = new M68kCpuState { Cycles = 10 };
        state.A[1] = Request;
        Assert.True(Invoke(bus, Device - 6, state));
        SetControllerAndTrigger(bus, state, GamePortControllerType.Mouse);
        replies.Clear();

        bus.MoveGamePortMouse(0, 3, 0);
        state.Cycles = 20; service.ProcessPending(state);
        bus.MoveGamePortMouse(0, 0, -2);
        state.Cycles = 30; service.ProcessPending(state);
        const uint second = Data + EventSize;
        bus.WriteLong(second + InputEventLayout.NextEvent, uint.MaxValue);
        BeginRead(bus, state, 2 * EventSize);

        Assert.Equal(new[] { Request }, replies);
        Assert.Equal(2 * EventSize, bus.ReadLong(Request + ExecLayout.IOStdReq.Actual));
        Assert.Equal(second, bus.ReadLong(Data + InputEventLayout.NextEvent));
        Assert.Equal(0u, bus.ReadLong(second + InputEventLayout.NextEvent));
        Assert.Equal((ushort)3, bus.ReadWord(Data + InputEventLayout.X));
        Assert.Equal(unchecked((ushort)-2), bus.ReadWord(second + InputEventLayout.Y));
    }

    [Fact]
    public void RomGameportReportsAbsoluteChangesAndRelativeJoystickRepeats()
    {
        var bus = new Machine(MachineOptions.ForProfile(MachineProfile.A500Pal512KBoot).WithLiveAgnusDma(false)).Bus;
        InitializeDevice(bus);
        var replies = new List<uint>();
        using var service = new GameportDeviceServices(bus, HostDeviceTestMemory.Create(bus, ExecBase), replies.Add);
        Assert.True(service.TryInstall(ExecBase));

        var state = new M68kCpuState { Cycles = 10 };
        state.A[1] = Request; state.D[0] = 0;
        Assert.True(Invoke(bus, Device - 6, state));
        SetControllerAndTrigger(bus, state, GamePortControllerType.AbsoluteJoystick);
        replies.Clear();
        BeginRead(bus, state);
        bus.SetGamePortJoystick(0, up: true, down: false, left: false, right: true);
        state.Cycles = 20; service.ProcessPending(state);
        Assert.Equal(new[] { Request }, replies);
        Assert.Equal((ushort)1, bus.ReadWord(Data + 0x0A));
        Assert.Equal(unchecked((ushort)-1), bus.ReadWord(Data + 0x0C));

        replies.Clear(); BeginRead(bus, state);
        state.Cycles = 21; service.ProcessPending(state);
        Assert.Empty(replies); // Absolute joysticks do not autorepeat.

        SetControllerAndTrigger(bus, state, GamePortControllerType.RelativeJoystick);
        replies.Clear(); BeginRead(bus, state);
        state.Cycles = service.GetNextDeadline(state.Cycles, long.MaxValue);
        service.ProcessPending(state);
        Assert.Equal(new[] { Request }, replies);
        Assert.Equal((ushort)1, bus.ReadWord(Data + 0x0A));
        Assert.Equal(unchecked((ushort)-1), bus.ReadWord(Data + 0x0C));
    }

    private static void SetControllerAndTrigger(AmigaBus bus, M68kCpuState state, GamePortControllerType type)
    {
        bus.ClearMemory(Data, 8); bus.WriteByte(Data, (byte)type, state.Cycles); bus.WriteWord(Request + 0x1C, 11); bus.WriteLong(Request + 0x28, Data); bus.WriteLong(Request + 0x24, 1);
        Assert.True(Invoke(bus, Device - 30, state));
        bus.ClearMemory(Data, 8); bus.WriteByte(Data + 5, 1, state.Cycles); bus.WriteByte(Data + 7, 1, state.Cycles); bus.WriteWord(Request + 0x1C, 13); bus.WriteLong(Request + 0x28, Data); bus.WriteLong(Request + 0x24, 8);
        Assert.True(Invoke(bus, Device - 30, state));
    }

    private static void BeginRead(AmigaBus bus, M68kCpuState state, uint length = EventSize)
    {
        bus.WriteWord(Request + ExecLayout.IORequest.Command, (ushort)GamePortCommand.ReadEvent);
        bus.WriteLong(Request + ExecLayout.IOStdReq.Data, Data);
        bus.WriteLong(Request + ExecLayout.IOStdReq.Length, length);
        bus.WriteByte(Request + ExecLayout.IORequest.Flags, 0, state.Cycles);
        Assert.True(Invoke(bus, Device - 30, state));
    }

    private static void InitializeDevice(AmigaBus bus)
    {
        bus.WriteLong(ExecBase + 0x15E, Device); bus.WriteLong(ExecBase + 0x162, 0); bus.WriteLong(ExecBase + 0x166, Device);
        bus.WriteLong(Device, ExecBase + 0x162); bus.WriteLong(Device + 4, ExecBase + 0x15E); bus.WriteLong(Device + 0x0A, Name);
        foreach (var (index, value) in "gameport.device\0".Select((value, index) => (index, value))) bus.WriteByte(Name + (uint)index, (byte)value, 0);
    }

    private static bool Invoke(AmigaBus bus, uint address, M68kCpuState state)
        => bus.ReadWord(address) == 0xFF00 && bus.TryInvokeHostGateway(address, bus.ReadLong(address + 2), state);
}
