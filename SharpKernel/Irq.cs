// Irq.cs - interrupt objects (Phase 3b) and OpWaitAny (Phase 3a).
//
// ------------------------------------------------------------------ IRQ objects
// An MSI-X table entry of a claimed device is bound to a kernel vector from a pool (FirstVec .. FirstVec+VecCount-1).
// The pool IS the vector->handler table: IrqObj pool[v - FirstVec]. The objects are allocated once and never freed,
// so an ISR can never touch freed memory. A binding is owned by the DEVICE (like a DMA pin), not by the handle:
//     OpIrqBind  A0 = dev slot (Right.Irq), A1 = MSI-X table entry   -> slot of an Irq handle (Wait | Irq, no Transfer)
//     OpIrqAck   A0 = irq slot                                        -> number of interrupts since the last ack (>= 0),
//                                                                        and the counter is cleared. EClosed = binding gone.
//     OpWaitAny can wait for an Irq handle: it is "ready" while Pending != 0.
// Driver loop (no lost wake-ups, because the counter keeps interrupts that arrive while you are not waiting):
//     WaitAny(mask) -> IrqAck(h) -> drain the device's queues -> repeat
// The vector is released only after the device was quiesced (Devices.Close -> MsixDown). A stale handle (the
// binding was torn down, maybe re-used by another device) is detected by Gen and fails with EClosed.
//
// ISR context rules: no Mutex (Mutex.Acquire is a silent no-op at IrqDepth != 0), no Heap, no printing.
// IrqObj.Lock is a SpinLock (IF off). Lock order: DevMutex -> IrqObj.Lock -> Proc.Done.Guard -> RqLock -> IpiLock.
//
// ------------------------------------------------------------------ OpWaitAny
//     OpWaitAny  A0 = 64-bit mask, bit i = handle slot i. Each handle must be a Channel (Right.Recv), a Process
//                (Right.Wait) or an Irq (Right.Wait).
//                -> slot index (0..63) of the LOWEST ready object, a negative error, or 64 = "parked".
// Ready: channel = a message is waiting or the peer is gone; process = it has ended; irq = Pending != 0 or stale.
// 64 means the call registered waiters and the doorbell parked (or was about to park) the thread. Sys.WaitAny loops
// until it gets something else; the second call finds the object ready and returns its index.
//
// Proc.WaitMask = "armed": cleared by whoever wakes the thread, under Done.Guard (ParkIf / WakeClear).
// Proc.WaitSet  = "registered": which slots hold a Waiter pointer to this process. Owner thread only. A waker removes only
// ITS registration, so Channels.Unpark (called by Doorbell after every wait) removes the others.

unsafe struct IrqObj
{
    public SpinLock Lock;       // guards everything below, taken from the ISR
    public uint Bound;          // 1 while a device owns this vector
    public uint Gen;            // bumped on every unbind: older handles fail
    public uint Pending;        // interrupts since the last OpIrqAck (saturates)
    public uint Vec;
    public uint Entry;          // MSI-X table entry
    public Proc* Waiter;        // process parked on it (through OpWaitAny)
    public Device* Dev;
    public ulong Count;         // total interrupts, for diagnostics
}

static unsafe class Irqs
{
    public const uint FirstVec = 64, VecCount = 64;     // 0x40..0x7F: below 128 because the stubs use `push imm8`
    public const ulong StubBase = 0x900;                // code page: 64 stubs of 16 bytes, 0x900..0xCFF
    public static ulong Strays;

    static IrqObj* pool;

    // Thread context, once, after Heap.Init (next to Devices.Init).
    public static bool Init()
    {
        pool = Heap.AllocZero<IrqObj>(VecCount);
        if (pool == null) return false;
        for (uint i = 0; i < VecCount; i++) pool[i].Vec = FirstVec + i;
        return true;
    }

    public static IrqObj* ByVec(uint vec) => pool + (vec - FirstVec);

    // Any context, o->Lock held. Wakes the process parked on this object.
    static void WakeProc(Proc* w)
    {
        Thread* t = w->Main;
        if (t != null) Sched.WakeClear(&w->Done, t, &w->WaitMask);
        else w->WaitMask = 0;
    }

    // ------------------------------------------------------------ ISR

    // Interrupt context, called from Cpu.Dispatch before the EOI.
    public static void OnVector(uint v)
    {
        if (pool == null) return;
        IrqObj* o = pool + (v - FirstVec);
        ulong f = Lock.Acquire(&o->Lock);
        if (o->Bound == 0) Strays++;
        else
        {
            if (o->Pending < 0x7FFFFFFF) o->Pending++;
            o->Count++;
            Proc* w = o->Waiter;
            if (w != null) { o->Waiter = null; WakeProc(w); }
        }
        Lock.Release(&o->Lock, f);
    }

    // ------------------------------------------------------------ binding (DevMutex held by the caller)

    public static IrqObj* Alloc(Device* d, uint entry)
    {
        if (pool == null) return null;
        for (uint i = 0; i < VecCount; i++)
        {
            IrqObj* o = pool + i;
            if (o->Bound != 0) continue;
            ulong f = Lock.Acquire(&o->Lock);
            o->Bound = 1; o->Pending = 0; o->Waiter = null; o->Dev = d; o->Entry = entry;
            Lock.Release(&o->Lock, f);
            return o;
        }
        return null;
    }

    // The device is stopped (bus master off, so it cannot send the message any more). Old handles become stale.
    public static void Free(IrqObj* o)
    {
        ulong f = Lock.Acquire(&o->Lock);
        o->Bound = 0;
        o->Gen++;
        o->Pending = 0;
        o->Dev = null;
        Proc* w = o->Waiter;
        o->Waiter = null;
        if (w != null) WakeProc(w);                     // it finds the handle stale: WaitAny returns, IrqAck says EClosed
        Lock.Release(&o->Lock, f);
    }

    // ------------------------------------------------------------ handle side

    public static int DoAck(Proc* p, ulong slot)
    {
        if (!Handles.TryGet(p, slot, out Handle* h)) return Rings.EBadObj;
        if (!h->Is(HandleKind.Irq)) return Rings.EType;
        IrqObj* o = (IrqObj*)h->Obj;
        int r;
        ulong f = Lock.Acquire(&o->Lock);
        if (o->Bound == 0 || o->Gen != h->Gen) r = Rings.EClosed;
        else { r = (int)o->Pending; o->Pending = 0; }
        Lock.Release(&o->Lock, f);
        return r;
    }

    // Handles.Release: the handle is gone.
    public static void CloseHandle(Proc* p, IrqObj* o)
    {
        ulong f = Lock.Acquire(&o->Lock);
        if (o->Waiter == p) o->Waiter = null;
        Lock.Release(&o->Lock, f);
    }

    // WaitAny: 1 = ready now, 0 = not ready and p is registered as the waiter.
    public static int ArmOrReady(Proc* p, Handle* h)
    {
        IrqObj* o = (IrqObj*)h->Obj;
        int r = 0;
        ulong f = Lock.Acquire(&o->Lock);
        if (o->Bound == 0 || o->Gen != h->Gen || o->Pending != 0) r = 1;
        else o->Waiter = p;
        Lock.Release(&o->Lock, f);
        return r;
    }

    // Channels.Unpark.
    public static void CancelWait(Proc* p, IrqObj* o)
    {
        ulong f = Lock.Acquire(&o->Lock);
        if (o->Waiter == p) o->Waiter = null;
        Lock.Release(&o->Lock, f);
    }
}

static unsafe class WaitAnyOp
{
    public const int Parked = 64;

    static int Validate(Handle* h)
    {
        if (h->Is(HandleKind.Channel)) return h->Has(Right.Recv) ? 0 : Rings.ENoCap;
        if (h->Is(HandleKind.Process)) return h->Has(Right.Wait) ? 0 : Rings.ENoCap;
        if (h->Is(HandleKind.Irq)) return h->Has(Right.Wait) ? 0 : Rings.ENoCap;
        return Rings.EType;
    }

    // 1 = ready, 0 = registered, negative = error. Takes the object's own lock.
    static int ArmOrReady(Proc* p, Handle* h)
    {
        if (h->Is(HandleKind.Channel)) return Channels.ArmOrReady(p, h);
        if (h->Is(HandleKind.Process)) return ProcRefs.ArmOrReady(p, (ProcRef*)h->Obj);
        return Irqs.ArmOrReady(p, h);
    }

    // Ring worker (thread context). Nothing is changed unless every bit names a waitable handle.
    public static int Do(Proc* p, ulong mask)
    {
        if (p->Handles == null || mask == 0) return Rings.EInval;
        if (p->WaitSet != 0) return Rings.EBusy;

        for (uint i = 0; i < Handles.Max; i++)
        {
            if (((mask >> (int)i) & 1) == 0) continue;
            if (!Handles.TryGet(p, i, out Handle* h)) return Rings.EBadObj;
            int v = Validate(h);
            if (v != 0) return v;
        }

        p->WaitMask = mask;                                     // armed before the first waiter can find us
        for (uint i = 0; i < Handles.Max; i++)
        {
            if (((mask >> (int)i) & 1) == 0) continue;
            Handles.TryGet(p, i, out Handle* h);
            int r = ArmOrReady(p, h);
            if (r != 0)                                         // ready, or an error: undo what we registered
            {
                p->WaitMask = 0;
                Channels.Unpark(p);
                return r < 0 ? r : (int)i;
            }
            p->WaitSet |= 1UL << (int)i;
        }
        return Parked;                                          // Rings.Doorbell parks us if nobody woke us meanwhile
    }
}