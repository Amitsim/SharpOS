// Channels.cs - Phase 7: kernel-mediated channels. Small typed messages, optionally carrying ONE handle.
//
// Why not shared pages any more (Phase 4c): the kernel could not see inside them, so a handle could not
// travel with the data, a hostile peer could write garbage indices, and a kernel-side producer (the
// keyboard) would have been a special case. Now the kernel owns the queues:
//   - data and handle arrive together or not at all,
//   - a peer cannot corrupt the queue, only fill it (EFull) or close it (EClosed),
//   - the kernel itself can be one end (input events).
// Bulk data does not go through here: send a memory object handle, the receiver maps it (zero copy).
//
// A channel has two sides. Queue 0 carries messages sent by side 0 (read by side 1), queue 1 the reverse.
// 16 messages per queue. A message is 112 bytes in the kernel:
//   +0 Type u32, +4 Len u32 (<= 48), +8 Handle (56 bytes, Kind 0 = none), +64 Data[48]
//
// Ops (all under RingMutex, run by the ring worker):
//   OpChanCreate  (no args)                                  -> slot0 | slot1 << 16   both ends in your table
//   OpChanSend    A0 = slot, A1 = payload va, A2 = len, A3 = type, A4 = handle slot (>= 16: none),
//                 A5 = rights mask for the transferred handle (0 = keep all)         -> 0
//   OpChanRecv    A0 = slot, A1 = va of a 64-byte record { type, len, handle slot (or 0xFFFFFFFF), pad, data[48] }
//                                                            -> 1 delivered, 0 empty, EClosed empty and peer gone
//   OpChanWait    A0 = slot                                  -> 0 something to read (or peer gone), 1 parked
//
// Sending a handle: files, directories and memory objects are COPIED (the object's refcount goes up),
// channel ends are MOVED. The handle must carry RTransfer. A handle in flight keeps its object alive; if
// the channel dies first the message handles are closed with it.
//
// A channel is freed when both sides have no handle left. Closing a side wakes a peer parked in OpChanWait.
// Known limit: two channels that each hold the other's end in an undelivered message are never freed.

unsafe struct Channel
{
    public Mutex Mu;                           // guards everything below
    public uint Open0, Open1;                  // handles referencing each side (the kernel's end counts as one)
    public uint Head0, Tail0, Head1, Tail1;    // queue 0 = sent by side 0, queue 1 = sent by side 1
    public Proc* Waiter0;                      // process parked in OpChanWait receiving on side 0
    public Proc* Waiter1;                      // ... on side 1
    public byte* Q0;
    public byte* Q1;
}

static unsafe class Channels
{
    const uint Slots = 16;
    const uint MsgSize = 112, HOff = 8, DataOff = 64, MaxPayload = 48;
    const uint RChan = Handles.RSend | Handles.RRecv | Handles.RTransfer;

    static byte* Msg(Channel* c, uint q, uint idx) => (q == 0 ? c->Q0 : c->Q1) + (ulong)(idx & (Slots - 1)) * MsgSize;

    // ------------------------------------------------------------ creation

    // Both sides open once (the caller installs one handle per side).
    static Channel* New()
    {
        ulong sz = (ulong)sizeof(Channel) + 2UL * Slots * MsgSize;
        Channel* c = (Channel*)Heap.AllocZero(sz);
        if (c == null) return null;
        c->Q0 = (byte*)(c + 1);
        c->Q1 = c->Q0 + (ulong)Slots * MsgSize;
        c->Open0 = 1;
        c->Open1 = 1;
        return c;
    }

    static void Fill(Handle* h, Channel* c, uint side, uint rights)
    {
        h->Obj = c;
        h->Side = side;
        h->Rights = rights;
        h->Kind = Handles.KChan;                                    // last
    }

    // Shell (`link`): a connected pair of handles that are not in any table yet. Thread context.
    public static bool CreatePair(Handle* a, Handle* b)
    {
        Channel* c = New();
        if (c == null) return false;
        Fill(a, c, 0, RChan);
        Fill(b, c, 1, RChan);
        return true;
    }

    // Input channel: the kernel holds side 0 (it only sends), *h becomes side 1 (receive only).
    // The caller owns the kernel's reference and must give it back with CloseKernelEnd.
    public static Channel* CreateKernel(Handle* h)
    {
        Channel* c = New();
        if (c == null) return null;
        Fill(h, c, 1, Handles.RRecv);
        return c;
    }

    // Thread context (takes RingMutex): the kernel lets go of side 0.
    public static void CloseKernelEnd(Channel* c) => CloseEnd(null, c, 0);

    // OpChanCreate
    public static int DoCreate(Proc* p)
    {
        if (p->Handles == null) return Rings.EInval;
        int s0 = -1, s1 = -1;
        for (uint i = 0; i < Handles.Max; i++)
        {
            if (p->Handles[i].Kind != Handles.KNone) continue;
            if (s0 < 0) s0 = (int)i;
            else { s1 = (int)i; break; }
        }
        if (s1 < 0) return Rings.EBusy;

        Channel* c = New();
        if (c == null) return Rings.ENoMem;
        Fill(p->Handles + s0, c, 0, RChan);
        Fill(p->Handles + s1, c, 1, RChan);
        return s0 | (s1 << 16);
    }

    // ------------------------------------------------------------ teardown / waking

        // c->Mu held. Wakes the process parked on `side`, if any.
    static void WakeWaiter(Channel* c, uint side)
    {
        Proc* w = side == 0 ? c->Waiter0 : c->Waiter1;
        if (w == null) return;
        if (side == 0) c->Waiter0 = null; else c->Waiter1 = null;
        Thread* t = w->Main;
        if (t != null) Sched.WakeClear(&w->Done, t, &w->WaitSlot);
        else w->WaitSlot = 0;
    }

        // p will not stay parked (async doorbell, killed, exit). Owner thread or teardown. Takes the object's lock.
    public static void Unpark(Proc* p)
    {
        uint ws = p->WaitSlot;
        if (ws == 0) return;
        Handle* h = Handles.Get(p, (ulong)ws - 1);
        if (h != null)
        {
            if (h->Kind == Handles.KProc) ProcRefs.CancelWait(p, (ProcRef*)h->Obj);
            else if (h->Kind == Handles.KChan)
            {
                Channel* c = (Channel*)h->Obj;
                Mutex.Acquire(&c->Mu);
                if (h->Side == 0) { if (c->Waiter0 == p) c->Waiter0 = null; }
                else { if (c->Waiter1 == p) c->Waiter1 = null; }
                Mutex.Release(&c->Mu);
            }
        }
        p->WaitSlot = 0;
    }

        // One handle on `side` is gone. Takes c->Mu itself: the caller must NOT hold it.
    public static void CloseEnd(Proc* p, Channel* c, uint side)
    {
        Mutex.Acquire(&c->Mu);
        if (side == 0) { if (c->Open0 != 0) c->Open0--; if (p != null && c->Waiter0 == p) c->Waiter0 = null; }
        else           { if (c->Open1 != 0) c->Open1--; if (p != null && c->Waiter1 == p) c->Waiter1 = null; }
        WakeWaiter(c, 1 - side);
        bool dead = c->Open0 == 0 && c->Open1 == 0;
        Mutex.Release(&c->Mu);
        if (dead) Free(c);                 // nobody can reference it any more; in-flight handles close other channels, lock-free of this one
    }

    // Undelivered messages still own their handles.
    static void Free(Channel* c)
    {
        for (uint q = 0; q < 2; q++)
        {
            uint head = q == 0 ? c->Head0 : c->Head1;
            uint tail = q == 0 ? c->Tail0 : c->Tail1;
            for (uint i = head; i != tail; i++)
            {
                Handle* mh = (Handle*)(Msg(c, q, i) + HOff);
                if (mh->Kind != Handles.KNone) Handles.Release(null, mh, false);
            }
        }
        Heap.Free(c);
    }

    // ------------------------------------------------------------ send

    public static int DoSend(Proc* p, Sqe* e)
    {
        Handle* h = Handles.Get(p, e->A0);
        if (h == null) return Rings.EBadObj;
        if (h->Kind != Handles.KChan) return Rings.EType;
        if ((h->Rights & Handles.RSend) == 0) return Rings.ENoCap;

        Channel* c = (Channel*)h->Obj;
        ulong len = e->A2;
        if (len > MaxPayload) return Rings.E2Big;
        if (len != 0 && !Rings.UserRange(p->Pml4, e->A1, len)) return Rings.EFault;

        Handle* tx = null;
        if (e->A4 < Handles.Max)
        {
            tx = Handles.Get(p, e->A4);
            if (tx == null) return Rings.EBadObj;
            if ((tx->Rights & Handles.RTransfer) == 0) return Rings.ENoCap;
            if (tx->Kind == Handles.KChan && tx->Obj == (void*)c) return Rings.EInval;
            if (tx->Kind == Handles.KChan && p->WaitSlot == e->A4 + 1) return Rings.EBusy;
        }

        Mutex.Acquire(&c->Mu);
        int r = SendLocked(p, e, c, h->Side, len, tx);
        Mutex.Release(&c->Mu);
        return r;
    }

    static int SendLocked(Proc* p, Sqe* e, Channel* c, uint side, ulong len, Handle* tx)
    {
        uint peerOpen = side == 0 ? c->Open1 : c->Open0;
        if (peerOpen == 0) return Rings.EClosed;
        uint head = side == 0 ? c->Head0 : c->Head1;
        uint tail = side == 0 ? c->Tail0 : c->Tail1;
        if (tail - head >= Slots) return Rings.EFull;

        byte* m = Msg(c, side, tail);
        Heap.Fill(m, 0, MsgSize);
        if (len != 0 && !Rings.CopyIn(p->Pml4, e->A1, m + DataOff, len)) return Rings.EFault;
        *(uint*)m = (uint)e->A3;
        *(uint*)(m + 4) = (uint)len;

        if (tx != null)
        {
            uint mask = e->A5 == 0 ? 0xFFFFFFFFu : (uint)e->A5;
            Handles.Transfer(tx, (Handle*)(m + HOff), mask);
        }
        if (side == 0) c->Tail0++; else c->Tail1++;
        WakeWaiter(c, 1 - side);
        return 0;
    }

        // The kernel is side 0 of an input channel. Takes c->Mu itself.
    public static bool KernelSend(Channel* c, uint type, uint* words, uint nwords)
    {
        if (nwords > 12) return false;
        Mutex.Acquire(&c->Mu);
        bool ok = false;
        if (c->Open1 != 0 && c->Tail0 - c->Head0 < Slots)
        {
            byte* m = Msg(c, 0, c->Tail0);
            Heap.Fill(m, 0, MsgSize);
            *(uint*)m = type;
            *(uint*)(m + 4) = nwords * 4;
            for (uint i = 0; i < nwords; i++) ((uint*)(m + DataOff))[i] = words[i];
            c->Tail0++;
            WakeWaiter(c, 1);
            ok = true;
        }
        Mutex.Release(&c->Mu);
        return ok;
    }

    // ------------------------------------------------------------ receive

        public static int DoRecv(Proc* p, ulong slot, ulong va)
    {
        Handle* h = Handles.Get(p, slot);
        if (h == null) return Rings.EBadObj;
        if (h->Kind != Handles.KChan) return Rings.EType;
        if ((h->Rights & Handles.RRecv) == 0) return Rings.ENoCap;

        Channel* c = (Channel*)h->Obj;
        Mutex.Acquire(&c->Mu);
        int r = RecvLocked(p, c, 1 - h->Side, va);
        Mutex.Release(&c->Mu);
        return r;
    }

    static int RecvLocked(Proc* p, Channel* c, uint q, ulong va)
    {
        uint head = q == 0 ? c->Head0 : c->Head1;
        uint tail = q == 0 ? c->Tail0 : c->Tail1;
        if (head == tail)
        {
            uint senderOpen = q == 0 ? c->Open0 : c->Open1;
            return senderOpen == 0 ? Rings.EClosed : 0;
        }

        byte* m = Msg(c, q, head);
        Handle* mh = (Handle*)(m + HOff);
        int ns = -1;
        if (mh->Kind != Handles.KNone)
        {
            ns = Handles.Alloc(p);
            if (ns < 0) return Rings.EBusy;
        }

        byte* rec = stackalloc byte[64];
        Heap.Fill(rec, 0, 64);
        *(uint*)rec = *(uint*)m;
        *(uint*)(rec + 4) = *(uint*)(m + 4);
        *(uint*)(rec + 8) = ns < 0 ? 0xFFFFFFFFu : (uint)ns;
        Heap.Copy(rec + 16, m + DataOff, MaxPayload);
        if (!Files.CopyOut(p->Pml4, va, rec, 64)) return Rings.EFault;

        if (ns >= 0) Heap.Copy(p->Handles + ns, mh, (ulong)sizeof(Handle));
        Heap.Fill(mh, 0, (ulong)sizeof(Handle));
        if (q == 0) c->Head0++; else c->Head1++;
        return 1;
    }

    // ------------------------------------------------------------ wait

        public static int Wait(Proc* p, ulong slot)
    {
        if (p->WaitSlot != 0) return Rings.EBusy;
        Handle* h = Handles.Get(p, slot);
        if (h == null) return Rings.EBadObj;
        if (h->Kind != Handles.KChan) return Rings.EType;
        if ((h->Rights & Handles.RRecv) == 0) return Rings.ENoCap;

        Channel* c = (Channel*)h->Obj;
        uint q = 1 - h->Side;
        int r = 0;
        Mutex.Acquire(&c->Mu);
        uint head = q == 0 ? c->Head0 : c->Head1;
        uint tail = q == 0 ? c->Tail0 : c->Tail1;
        uint senderOpen = q == 0 ? c->Open0 : c->Open1;
        if (head == tail && senderOpen != 0)
        {
            p->WaitSlot = (uint)slot + 1;                 // visible before a waker can find us
            if (h->Side == 0) c->Waiter0 = p; else c->Waiter1 = p;
            r = 1;
        }
        Mutex.Release(&c->Mu);
        return r;
    }
}
