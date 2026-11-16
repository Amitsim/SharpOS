// Locks.cs - every global lock lives in one page (64 bytes each), allocated early.
//
// RingMutex -> FatMutex -> NvmeMutex -> HeapMutex -> PmmMutex / PagingMutex
// Spinlocks (IF off while held): Guard of a WaitQueue -> SchedLock -> IpiLock. ConsoleLock is a leaf.

static unsafe class Locks
{
    static byte* page;
    public static bool Ready;                                        // Phase 8a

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

    public static Mutex* PmmMutex() => (Mutex*)(page + 0x000);
    public static Mutex* HeapMutex() => (Mutex*)(page + 0x040);
    public static Mutex* PagingMutex() => (Mutex*)(page + 0x080);
    public static Mutex* ConsoleMutex() => (Mutex*)(page + 0x0C0);
    public static WaitQueue* KeyboardQueue() => (WaitQueue*)(page + 0x100);
    public static SpinLock* SchedLock() => (SpinLock*)(page + 0x140);
    public static Mutex* NvmeMutex() => (Mutex*)(page + 0x180);
    public static WaitQueue* RingQueue() => (WaitQueue*)(page + 0x1C0);
    public static Mutex* RingMutex() => (Mutex*)(page + 0x200);
    public static Mutex* FatMutex() => (Mutex*)(page + 0x240);      // Phase 5: guards all Fat state
    public static SpinLock* ExitLock() => (SpinLock*)(page + 0x280); // Phase 6: guards the exit records
    public static SpinLock* ConsoleLock() => (SpinLock*)(page + 0x2C0);   // IRQ-safe, leaf: nothing is taken inside it
    public static SpinLock* IpiLock() => (SpinLock*)(page + 0x300);       // leaf: guards the LAPIC ICR
}
