// PerCpu.cs - one of these per CPU, reached through GS_BASE while the kernel runs.
// Offsets are hard-coded in the stubs in Cpu.cs (This=0x10, Current=0x18, IrqDepth=0x38, syscall uses 0x00/0x08,
// the ISR exit path uses 0x58). Change a field above +0x84 freely, but change one below it and you must change the stub.
//
// GS rule: in ring 0 GS_BASE = this struct, KERNEL_GS_BASE = user's GS (0). In ring 3 they are swapped.
// The ISR entry/exit and the syscall stub execute swapgs so this holds. Code that can be preempted must read
// per-CPU fields with ONE instruction (Cpu.CurrentThread, Cpu.IrqDepth); anything else needs IF=0.
unsafe struct PerCpu
{
    public ulong UserRsp;       // +0x00 syscall scratch
    public ulong KernelRsp;     // +0x08 stack the syscall entry switches to (same value as TSS.RSP0)
    public PerCpu* Self;        // +0x10
    public Thread* Current;     // +0x18
    public Thread* Idle;        // +0x20
    public ulong CurFs;         // +0x28 what is in MSR FS_BASE
    public ulong Cr3;           // +0x30 address space (PML4 physical address, no PCID bits) loaded on this CPU
    public uint IrqDepth;       // +0x38
    public uint NeedResched;    // +0x3C
    public uint Id;             // +0x40 index in Cpu.Table
    public uint ApicId;         // +0x44
    public ulong Tss;           // +0x48
    public ulong Gdt;           // +0x50
    public uint* PrevOnCpu;     // +0x58 &OnCpu of the thread we just switched away from; the ISR exit clears it
    public uint Idling;         // +0x60 1 while this CPU runs its idle thread (read by other CPUs)
    public uint TlbAck;         // +0x64 set to 1 by the TLB IPI handler once it has invalidated
    public ulong Ticks;         // +0x68 LAPIC timer interrupts seen by this CPU (tickless: only real wakeups)
    public ulong Switches;      // +0x70 times this CPU switched to a non-idle thread
    public uint ApReady;        // +0x78 AP -> BSP: setup done
    public uint ApGo;           // +0x7C BSP -> AP: you are in Cpu.Table, enable interrupts
    public uint UserFaults;     // +0x80 ring-3 faults taken on this CPU (written only by this CPU, IF off)

    // scheduler
    public SpinLock RqLock;     // +0x84 protects the run queue, the sleeper list and their threads' State/Queued/InTimer
    public Thread* RqHead;      // +0x88 Ready threads homed here, oldest first
    public Thread* RqTail;      // +0x90
    public Thread* TimerHead;   // +0x98 sleepers homed here, earliest WakeTsc first
    public ulong Deadline;      // +0xA0 TSC value the hardware timer is armed for (0 = off)
    public uint RqLen;          // +0xA8
    public uint Pad2;           // +0xAC

    // TLB. 64 pairs { assignment generation, TlbGen } this CPU last saw for each PCID.
    public ulong* PcidSeen;     // +0xB0 null unless PCID is on
}