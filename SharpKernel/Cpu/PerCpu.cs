// Per-CPU state reached through GS_BASE while executing in ring 0.
//
// WARNING: Field offsets from +0x00 through +0x80 are hard-coded in Processor.cs and Syscall.cs assembly stubs
// (UserRsp=0x00, KernelRsp=0x08, Self=0x10, Current=0x18, IrqDepth=0x38, PrevOnCpu=0x58). Do not reorder them.

using System.Runtime.InteropServices;

namespace SharpKernel.Cpu;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PerCpu
{
    public ulong UserRsp;       // +0x00 syscall scratch
    public ulong KernelRsp;     // +0x08 stack switched to on syscall entry (matches TSS.RSP0)
    public PerCpu* Self;        // +0x10
    public Thread* Current;     // +0x18
    public Thread* Idle;        // +0x20
    public ulong CurrentFsBase;         // +0x28 cached MSR_FS_BASE
    public ulong Cr3;           // +0x30 loaded PML4 physical address (without PCID bits)
    public uint IrqDepth;       // +0x38
    public uint NeedsReschedule;    // +0x3C
    public uint Id;             // +0x40 index in Processor.Table
    public uint ApicId;         // +0x44
    public ulong Tss;           // +0x48
    public ulong Gdt;           // +0x50
    public uint* PrevOnCpu;     // +0x58 &OnCpu of the thread switched away from; cleared by ISR exit
    public uint Idling;         // +0x60 1 while running the idle thread
    public uint TlbShootdownAcknowledged;         // +0x64 set to 1 by the TLB shootdown IPI handler
    public ulong Ticks;         // +0x68 LAPIC timer interrupts handled on this CPU
    public ulong Switches;      // +0x70 context switches to non-idle threads
    public uint ApplicationProcessorReady;        // +0x78 AP -> BSP readiness handshake
    public uint ApplicationProcessorGo;           // +0x7C BSP -> AP go signal
    public uint UserFaults;     // +0x80 ring-3 exceptions on this CPU

    // Per-CPU scheduler queues
    public Synchronization.SpinLock RunQueueLock;     // +0x84 guards run queue, timer list, and owned threads' State/Queued/InTimer
    public Thread* RunQueueHead;      // +0x88
    public Thread* RunQueueTail;      // +0x90
    public Thread* TimerHead;   // +0x98
    public ulong Deadline;      // +0xA0 armed hardware timer TSC target (0 = disarmed)
    public uint RunQueueLength;          // +0xA8
    public uint Pad2;           // +0xAC

    // Per-PCID { Generation, TlbGeneration } tracking
    public ulong* PcidSeen;     // +0xB0
}
