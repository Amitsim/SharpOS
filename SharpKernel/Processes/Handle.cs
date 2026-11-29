using System.Runtime.InteropServices;
using SharpKernel.Abi;
using SharpKernel.Devices;
using SharpKernel.Cpu;
using SharpKernel.Memory;

namespace SharpKernel.Processes;

/// <summary>
/// Per-process capability entry (56 bytes, embedded directly inside <see cref="ChannelMessage"/>).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 56)]
internal unsafe struct Handle
{
    public HandleKind Kind;
    public HandleRights Rights;

    // Inline File / Directory / Irq metadata
    public uint Generation;
    public uint Start;
    public uint CurrentCluster;
    public uint CurrentIndex;
    public uint Size;
    public uint Position;

    // Kernel object handles (Channel, Memory, Process, Device, Irq)
    private void* _object;
    public VirtualAddress MappedAddress; // Active user mapping VA for Memory handles
    public uint Side;                   // Channel endpoint (0 or 1)
    private uint _reserved;

    public readonly bool IsNone => Kind == HandleKind.None;
    public readonly bool IsKind(HandleKind kind) => Kind == kind;
    public readonly bool HasRights(HandleRights required) => (Rights & required) == required;

    public readonly Channel* AsChannel() => (Channel*)_object;
    public readonly MemoryObject* AsMemory() => (MemoryObject*)_object;
    public readonly ProcessReference* AsProcessReference() => (ProcessReference*)_object;
    public readonly PciDevice* AsDevice() => (PciDevice*)_object;
    public readonly InterruptObject* AsIrq() => (InterruptObject*)_object;
    public readonly TimerObject* AsTimer() => (TimerObject*)_object;

    public static Handle CreateChannel(Channel* channel, uint side, HandleRights rights) => new()
    {
        Kind = HandleKind.Channel,
        Rights = rights,
        _object = channel,
        Side = side,
    };

    public static Handle CreateMemory(
        MemoryObject* memory,
        HandleRights rights,
        VirtualAddress mappedAddress = default) => new()
    {
        Kind = HandleKind.Memory,
        Rights = rights,
        _object = memory,
        MappedAddress = mappedAddress,
    };

    public static Handle CreateProcess(ProcessReference* reference, HandleRights rights) => new()
    {
        Kind = HandleKind.Process,
        Rights = rights,
        _object = reference,
    };

    public static Handle CreateDevice(PciDevice* device, HandleRights rights) => new()
    {
        Kind = HandleKind.Device,
        Rights = rights,
        _object = device,
    };

    public static Handle CreateIrq(InterruptObject* irq, uint generation, HandleRights rights) => new()
    {
        Kind = HandleKind.Irq,
        Rights = rights,
        Generation = generation,
        _object = irq,
    };

    public static Handle CreateInputSink(HandleRights rights) => new()
    {
        Kind = HandleKind.InputSink,
        Rights = rights,
    };

    public static Handle CreateTimer(TimerObject* timer, uint generation, HandleRights rights) => new()
    {
        Kind = HandleKind.Timer,
        Rights = rights,
        Generation = generation,
        _object = timer,
    };
}
