// Locks.cs - every global lock lives in one page (64 bytes each), allocated early.
//
// RingMutex -> FatMutex -> NvmeMutex -> HeapMutex -> PmmMutex / PagingMutex
// Spinlocks (IF off while held): Guard of a WaitQueue -> SchedLock -> IpiLock. ConsoleLock is a leaf.

static unsafe class Locks
{
    static byte* page;
    public static bool Ready;

    // Call right after Pmm.Init().
    public static bool Init()
    {
        ulong p = Pmm.AllocPage();
        if (p == 0) return false;
        Pmm.Zero(p, 1);
        page = (byte*)p;
        Ready = true;
        return true;
    }

    public static string NameOf(Mutex* m)
    {
        ulong a = (ulong)m, b = (ulong)page;
        if (a >= b && a < b + 4096)
        {
            ulong o = a - b;
            if (o == 0x000) return "Pmm";
            if (o == 0x040) return "Heap";
            if (o == 0x080) return "Paging";
            if (o == 0x180) return "Nvme";
            if (o == 0x200) return "Reg";
            if (o == 0x240) return "Fat";
            if (o == 0x340) return "Input";
            if (o == 0x380) return "Load";
            if (o == 0x400) return "Dev";
            return "other global";
        }
        return "per-object (Channel.Mu or ProcRef.Mu)";
    }

    public static Mutex* PmmMutex() => (Mutex*)(page + 0x000);
    public static Mutex* HeapMutex() => (Mutex*)(page + 0x040);
    public static Mutex* PagingMutex() => (Mutex*)(page + 0x080);
    public static Mutex* ConsoleMutex() => (Mutex*)(page + 0x0C0);
    public static WaitQueue* KeyboardQueue() => (WaitQueue*)(page + 0x100);
    public static SpinLock* SchedLock() => (SpinLock*)(page + 0x140);
    public static Mutex* NvmeMutex() => (Mutex*)(page + 0x180);
    public static WaitQueue* RingQueue() => (WaitQueue*)(page + 0x1C0);
    public static Mutex* RegMutex() => (Mutex*)(page + 0x200);   // process registry (was RingMutex's slot)
    public static Mutex* FatMutex() => (Mutex*)(page + 0x240);      // guards all Fat state
    public static SpinLock* ExitLock() => (SpinLock*)(page + 0x280); // guards the exit records
    public static SpinLock* ConsoleLock() => (SpinLock*)(page + 0x2C0);   // IRQ-safe, leaf: nothing is taken inside it
    public static SpinLock* IpiLock() => (SpinLock*)(page + 0x300);       // leaf: guards the LAPIC ICR
    public static Mutex* InputMutex() => (Mutex*)(page + 0x340);
    public static Mutex* LoadMutex() => (Mutex*)(page + 0x380);   // ELF loader (Elf.Build)
    public static WaitQueue* NvmeQueue() => (WaitQueue*)(page + 0x3C0);
    public static Mutex* DevMutex() => (Mutex*)(page + 0x400);      // guards Devices.cs state
}