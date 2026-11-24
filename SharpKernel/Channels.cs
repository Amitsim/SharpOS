// Channels.cs - kernel-mediated channels. Small typed messages, optionally carrying ONE handle.
//
// Why not shared pages any more: the kernel could not see inside them, so a handle could not
// travel with the data, a hostile peer could write garbage indices, and a kernel-side producer (the
// keyboard) would have been a special case. Now the kernel owns the queues:
//   - data and handle arrive together or not at all,
//   - a peer cannot corrupt the queue, only fill it (EFull) or close it (EClosed),
//   - the kernel itself can be one end (input events).
// Bulk data does not go through here: send a memory object handle, the receiver maps it (zero copy).
//
// A channel has two sides. S0.Out carries messages sent by side 0 (read by side 1), S1.Out the reverse.
// 16 messages per queue. A message is 112 bytes in the kernel:
//   +0 Type u32, +4 Len u32 (<= 48), +8 Handle (56 bytes, Kind 0 = none), +64 Data[48]
//
// Ops (run on the calling thread under c->Mu):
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


// Generic fixed-capacity power-of-two ring buffer (circular queue).
unsafe struct Ring<T> where T : unmanaged
{
    public T* Base;
    public uint Head, Tail, Mask;    // Mask = cap - 1 (cap must be a power of 2)

    public void Init(T* buf, uint cap) { Base = buf; Head = 0; Tail = 0; Mask = cap - 1; }
    public bool IsEmpty => Head == Tail;
    public bool IsFull => (Tail - Head) > Mask;
    public uint Count => Tail - Head;
    public T* PeekHead() => Base + (Head & Mask);
    public T* PeekTail() => Base + (Tail & Mask);
    public void Push() => Tail++;
    public void Pop() => Head++;
}

unsafe struct ChannelMsg
{
    public uint Type;            // +0
    public uint Len;             // +4
    public Handle Handle;        // +8  (56 bytes)
    public fixed byte Data[48];  // +64 (112 bytes total)
}

unsafe struct ChanSide
{
    public uint Open;
    public Proc* Waiter;               // process parked in OpChanWait receiving on THIS side
    public Ring<ChannelMsg> Out;       // outgoing queue: messages sent by THIS side
}

unsafe struct Channel
{
    public Mutex Mu;                   // guards everything below
    public ChanSide S0, S1;
}

static unsafe class Channels
{
    const uint Slots = 16;
    const uint MaxPayload = 48;
    const Right RChan = Right.Send | Right.Recv | Right.Transfer;

    static ChanSide* Side(Channel* c, uint side) => side == 0 ? &c->S0 : &c->S1;

    // ------------------------------------------------------------ creation

    // Both sides open once (the caller installs one handle per side).
    static Channel* New()
    {
        ulong sz = (ulong)sizeof(Channel) + 2UL * Slots * (ulong)sizeof(ChannelMsg);
        Channel* c = (Channel*)Heap.AllocZero(sz);
        if (c == null) return null;
        ChannelMsg* q0 = (ChannelMsg*)(c + 1);
        c->S0.Out.Init(q0, Slots);
        c->S1.Out.Init(q0 + Slots, Slots);
        c->S0.Open = 1;
        c->S1.Open = 1;
        return c;
    }

    static void Fill(Handle* h, Channel* c, uint side, Right rights)
    {
        h->Obj = c;
        h->Side = side;
        h->Rights = rights;
        h->Kind = HandleKind.Channel;                                    // last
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
        Fill(h, c, 1, Right.Recv);
        return c;
    }

    // Thread context: the kernel lets go of side 0.
    public static void CloseKernelEnd(Channel* c) => CloseEnd(null, c, 0);

    // OpChanCreate
    public static int DoCreate(Proc* p)
    {
        if (p->Handles == null) return Rings.EInval;
        int s0 = -1, s1 = -1;
        for (uint i = 0; i < Handles.Max; i++)
        {
            if (!p->Handles[i].Is(HandleKind.None)) 
                continue;

            if (s0 < 0) 
                s0 = (int)i;
            else { 
                s1 = (int)i;
                break; 
            }
        }
        if (s1 < 0) return Rings.EBusy;

        Channel* c = New();
        if (c == null) return Rings.ENoMem;
        Fill(p->Handles + s0, c, 0, RChan);
        Fill(p->Handles + s1, c, 1, RChan);
        return s0 | (s1 << 16);
    }

    // ------------------------------------------------------------ teardown / waking

    // c->Mu held. Wakes the process parked on `s`, if any.
    static void WakeWaiter(ChanSide* s)
    {
        Proc* w = s->Waiter;
        if (w == null) return;
        s->Waiter = null;
        Thread* t = w->Main;
        if (t != null) Sched.WakeClear(&w->Done, t, &w->WaitMask);
        else w->WaitMask = 0;
    }

    // p will not stay parked (async doorbell, killed, exit). Owner thread or teardown. Takes the object's lock.
    public static void Unpark(Proc* p)
    {
        ulong set = p->WaitSet;
        if (set == 0) { p->WaitMask = 0; return; }
        for (uint i = 0; set != 0; i++, set >>= 1)
        {
            if ((set & 1) == 0) continue;
            if (!Handles.TryGet(p, i, out Handle* h)) continue;
            if (h->Is(HandleKind.Process)) ProcRefs.CancelWait(p, (ProcRef*)h->Obj);
            else if (h->Is(HandleKind.Irq)) Irqs.CancelWait(p, (IrqObj*)h->Obj);
            else if (h->Is(HandleKind.Channel))
            {
                Channel* c = (Channel*)h->Obj;
                Mutex.Acquire(&c->Mu);
                ChanSide* s = Side(c, h->Side);
                if (s->Waiter == p) s->Waiter = null;
                Mutex.Release(&c->Mu);
            }
        }
        p->WaitSet = 0;
        p->WaitMask = 0;
    }

    // One handle on `side` is gone. Takes c->Mu itself: the caller must NOT hold it.
    public static void CloseEnd(Proc* p, Channel* c, uint side)
    {
        Mutex.Acquire(&c->Mu);
        ChanSide* me = Side(c, side);
        ChanSide* peer = Side(c, 1 - side);
        if (me->Open != 0) me->Open--;
        if (p != null && me->Waiter == p) me->Waiter = null;
        WakeWaiter(peer);
        bool dead = me->Open == 0 && peer->Open == 0;
        Mutex.Release(&c->Mu);
        if (dead) Free(c);                 // nobody can reference it any more; in-flight handles close other channels, lock-free of this one
    }

    // Undelivered messages still own their handles.
    static void Free(Channel* c)
    {
        for (uint q = 0; q < 2; q++)
        {
            Ring<ChannelMsg>* r = &Side(c, q)->Out;
            while (!r->IsEmpty)
            {
                ChannelMsg* m = r->PeekHead();
                if (!m->Handle.Is(HandleKind.None))
                    Handles.Release(null, &m->Handle, unmap: false);
                r->Pop();
            }
        }
        Heap.Free(c);
    }

    // ------------------------------------------------------------ send

    public static int DoSend(Proc* p, Sqe* e)
    {
        if (!Handles.TryGet(p, e->A0, out Handle* h))
            return Rings.EBadObj;
        if (!h->Is(HandleKind.Channel)) return Rings.EType;
        if (!h->Has(Right.Send)) return Rings.ENoCap;

        Channel* c = (Channel*)h->Obj;
        ulong len = e->A2;
        if (len > MaxPayload) return Rings.E2Big;
        if (len != 0 && !Rings.UserRange(p->Pml4, e->A1, len)) return Rings.EFault;

        Handle* tx = null;
        if (e->A4 < Handles.Max)
        {
            if (!Handles.TryGet(p, e->A4, out tx))
                return Rings.EBadObj;
            if (!tx->Has(Right.Transfer)) return Rings.ENoCap;
            if (tx->Is(HandleKind.Channel) && tx->Obj == (void*)c) return Rings.EInval;
            if (tx->Is(HandleKind.Channel) && ((p->WaitSet >> (int)e->A4) & 1) != 0) return Rings.EBusy;
        }

        Mutex.Acquire(&c->Mu);
        int r = SendLocked(p, e, c, h->Side, len, tx);
        Mutex.Release(&c->Mu);
        return r;
    }

    static int SendLocked(Proc* p, Sqe* e, Channel* c, uint side, ulong len, Handle* tx)
    {
        ChanSide* me = Side(c, side);
        ChanSide* peer = Side(c, 1 - side);
        if (peer->Open == 0) return Rings.EClosed;
        if (me->Out.IsFull) return Rings.EFull;

        ChannelMsg* m = me->Out.PeekTail();
        Heap.Fill(m, 0, (ulong)sizeof(ChannelMsg));
        if (len != 0 && !Rings.CopyIn(p->Pml4, e->A1, m->Data, len)) return Rings.EFault;
        m->Type = (uint)e->A3;
        m->Len = (uint)len;

        if (tx != null)
        {
            Right mask = e->A5 == 0 ? Right.All : (Right)e->A5;
            Handles.Transfer(tx, &m->Handle, mask);
        }
        me->Out.Push();
        WakeWaiter(peer);
        return 0;
    }

    // The kernel is side 0 of an input channel. Takes c->Mu itself.
    public static bool KernelSend(Channel* c, uint type, uint* words, uint nwords)
    {
        if (nwords > 12) return false;
        Mutex.Acquire(&c->Mu);
        bool ok = false;
        if (c->S1.Open != 0 && !c->S0.Out.IsFull)
        {
            ChannelMsg* m = c->S0.Out.PeekTail();
            Heap.Fill(m, 0, (ulong)sizeof(ChannelMsg));
            m->Type = type;
            m->Len = nwords * 4;
            for (uint i = 0; i < nwords; i++) ((uint*)m->Data)[i] = words[i];
            c->S0.Out.Push();
            WakeWaiter(&c->S1);
            ok = true;
        }
        Mutex.Release(&c->Mu);
        return ok;
    }

    // ------------------------------------------------------------ receive

    public static int DoRecv(Proc* p, ulong slot, ulong va)
    {
        if (!Handles.TryGet(p, slot, out Handle* h))
            return Rings.EBadObj;
        if (!h->Is(HandleKind.Channel)) return Rings.EType;
        if (!h->Has(Right.Recv)) return Rings.ENoCap;

        Channel* c = (Channel*)h->Obj;
        Mutex.Acquire(&c->Mu);
        int r = RecvLocked(p, Side(c, 1 - h->Side), va);
        Mutex.Release(&c->Mu);
        return r;
    }

    static int RecvLocked(Proc* p, ChanSide* peer, ulong va)
    {
        if (peer->Out.IsEmpty)
            return peer->Open == 0 ? Rings.EClosed : 0;

        ChannelMsg* m = peer->Out.PeekHead();
        int ns = -1;
        if (!m->Handle.Is(HandleKind.None))
        {
            ns = Handles.Alloc(p);
            if (ns < 0) 
                return Rings.EBusy;
        }

        byte* rec = stackalloc byte[64];
        Heap.Fill(rec, 0, 64);
        *(uint*)rec = m->Type;
        *(uint*)(rec + 4) = m->Len;
        *(uint*)(rec + 8) = ns < 0 ? 0xFFFFFFFFu : (uint)ns;
        Heap.Copy(rec + 16, m->Data, MaxPayload);
        if (!Files.CopyOut(p->Pml4, va, rec, 64)) return Rings.EFault;

        if (ns >= 0) Heap.Copy(p->Handles + ns, &m->Handle, (ulong)sizeof(Handle));
        Heap.Fill(&m->Handle, 0, (ulong)sizeof(Handle));
        peer->Out.Pop();
        return 1;
    }

    // ------------------------------------------------------------ wait

    public static int Wait(Proc* p, ulong slot)
    {
        if (p->WaitSet != 0) return Rings.EBusy;
        if (!Handles.TryGet(p, slot, out Handle* h))
            return Rings.EBadObj;
        if (!h->Is(HandleKind.Channel)) return Rings.EType;
        if (!h->Has(Right.Recv)) return Rings.ENoCap;

        Channel* c = (Channel*)h->Obj;
        int r = 0;
        Mutex.Acquire(&c->Mu);
        ChanSide* me = Side(c, h->Side);
        ChanSide* peer = Side(c, 1 - h->Side);
        if (peer->Out.IsEmpty && peer->Open != 0)
        {
            p->WaitMask = 1UL << (int)slot;                   // visible before a waker can find us
            p->WaitSet = 1UL << (int)slot;
            me->Waiter = p;
            r = 1;
        }
        Mutex.Release(&c->Mu);
        return r;
    }

    public static int ArmOrReady(Proc* p, Handle* h)       // 1 = ready, 0 = registered, EBusy = the side already has a waiter
    {
        Channel* c = (Channel*)h->Obj;
        int r = 0;
        Mutex.Acquire(&c->Mu);
        ChanSide* me = Side(c, h->Side);
        ChanSide* peer = Side(c, 1 - h->Side);
        if (!peer->Out.IsEmpty || peer->Open == 0) r = 1;
        else if (me->Waiter != null && me->Waiter != p) r = Rings.EBusy;
        else me->Waiter = p;
        Mutex.Release(&c->Mu);
        return r;
    }
}