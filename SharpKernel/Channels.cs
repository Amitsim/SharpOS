// Channels.cs - Phase 4c: app-to-app channels. One shared 4 KiB page, no kernel copies.
//
// Page layout (u32 words):
//   0x000  ring 0 header: Head, Tail, NeedsWakeup, Closed      side 0 -> side 1
//   0x040  ring 1 header: same                                 side 1 -> side 0
//   0x080  ring 0 slots, 16 x 64 bytes
//   0x480  ring 1 slots
// A slot is { u32 Type, u32 Len (receiver clamps to 56), 56 bytes payload }.
//
// Ownership: the producer owns Tail, the consumer owns Head, the kernel owns Closed.
// Both ends are untrusted. Each end keeps its OWN index privately and treats the peer's word as
// hostile: avail = peerTail - myHead must be <= 16, anything else is "peer is corrupt".
// The kernel only reads Head/Tail once, to decide "is there something to wake for".
//
// Producer: write slot, publish Tail, then if NeedsWakeup != 0 submit OpChanWake.
// Consumer: set NeedsWakeup (xchg), re-check Tail, then OpChanWait (the kernel re-checks too).
// (One CPU: plain stores are enough here. For SMP the NeedsWakeup/Tail pair needs a full fence.)
//
// Lifetime: Refs counts attached ends. The frame is freed when the last end detaches, which
// happens inside Rings.Unregister, i.e. when the process is destroyed. A dying end sets Closed on
// the ring it sent on and wakes a peer that is parked in OpChanWait.
//
// Locking: everything except Connect runs under RingMutex (the worker already holds it).

unsafe struct Channel
{
    public ulong Page;             // physical address of the shared page (kernel uses the identity map)
    public Proc* End0, End1;       // attached processes, null once detached
    public uint Refs;
}

unsafe struct ChanEnd { public Channel* C; public uint Side, Pad; }

static unsafe class Channels
{
    public const uint Max = 4;                               // channel slots per process
    public const ulong BaseVa = Rings.SysVa + 0x10000;       // slot i at BaseVa + i * 0x1000
    public const ulong HdrStride = 0x40;

    public static ulong Va(uint slot) => BaseVa + (ulong)slot * 0x1000;

    static ChanEnd* Lookup(Proc* p, ulong slot)
    {
        if (p->Chans == null || slot >= Max) return null;
        ChanEnd* e = p->Chans + slot;
        return e->C == null ? null : e;
    }

    // Thread context. a becomes side 0, b side 1. Both map the page read/write at Va(slot).
    public static bool Connect(Proc* a, Proc* b, uint* slotA, uint* slotB)
    {
        if (a == b || a->Chans == null || b->Chans == null) return false;

        uint sa = 0, sb = 0;
        while (sa < Max && a->Chans[sa].C != null) sa++;
        while (sb < Max && b->Chans[sb].C != null) sb++;
        if (sa == Max || sb == Max) return false;

        ulong pg = Pmm.AllocPage();
        if (pg == 0) return false;
        Pmm.Zero(pg, 1);

        Channel* c = (Channel*)Heap.AllocZero((ulong)sizeof(Channel));
        if (c == null) { Pmm.Free(pg, 1); return false; }
        c->Page = pg;

        // owned = false: FreeAddressSpace must not free this frame, the refcount does
        if (Paging.MapUser(a->Pml4, Va(sa), pg, true, false) != PageResult.Ok)
        { Heap.Free(c); Pmm.Free(pg, 1); return false; }
        if (Paging.MapUser(b->Pml4, Va(sb), pg, true, false) != PageResult.Ok)
        {
            Paging.Unmap(a->Pml4, Va(sa));
            Heap.Free(c); Pmm.Free(pg, 1);
            return false;
        }

        Mutex* m = Locks.RingMutex();
        Mutex.Acquire(m);
        c->End0 = a; c->End1 = b; c->Refs = 2;
        a->Chans[sa].C = c; a->Chans[sa].Side = 0;
        b->Chans[sb].C = c; b->Chans[sb].Side = 1;
        Mutex.Release(m);

        *slotA = sa; *slotB = sb;
        return true;
    }

    // RingMutex held. Wakes `peer` if it is parked on channel c.
    static void WakeWaiter(Proc* peer, Channel* c)
    {
        if (peer->WaitSlot == 0) return;
        if (peer->Chans[peer->WaitSlot - 1].C != c) return;
        peer->WaitSlot = 0;
        Thread* t = peer->Main;
        if (t != null) Sched.Complete(&peer->Done, t, false, 0);
    }

    // OpChanWait. 0 = something to read (or the peer is gone), 1 = nothing yet: if the app used the
    // blocking doorbell it stays parked until the peer wakes it. Parking is finished in Rings.Drain.
    public static int Wait(Proc* p, ulong slot)
    {
        ChanEnd* e = Lookup(p, slot);
        if (e == null) return Rings.EBadObj;

        uint* h = (uint*)(e->C->Page + (ulong)(1 - e->Side) * HdrStride);   // the ring we receive on
        uint head = h[0], tail = h[1], closed = h[3];                       // each word read once
        if (head != tail || closed != 0) return 0;

        h[2] = 1;                                                           // NeedsWakeup
        p->WaitSlot = (uint)slot + 1;
        return 1;
    }

    // OpChanWake: the producer says "I published something".
    public static int Wake(Proc* p, ulong slot)
    {
        ChanEnd* e = Lookup(p, slot);
        if (e == null) return Rings.EBadObj;

        Channel* c = e->C;
        Proc* peer = e->Side == 0 ? c->End1 : c->End0;
        if (peer == null) return 0;

        *(uint*)(c->Page + (ulong)e->Side * HdrStride + 8) = 0;             // clear NeedsWakeup on our send ring
        WakeWaiter(peer, c);
        return 0;
    }

    // RingMutex held (Rings.Unregister). Idempotent.
    public static void DetachAll(Proc* p)
    {
        if (p->Chans == null) return;
        for (uint i = 0; i < Max; i++)
        {
            ChanEnd* e = p->Chans + i;
            Channel* c = e->C;
            if (c == null) continue;
            e->C = null;

            Proc* peer;
            if (e->Side == 0) { c->End0 = null; peer = c->End1; }
            else { c->End1 = null; peer = c->End0; }

            *(uint*)(c->Page + (ulong)e->Side * HdrStride + 12) = 1;        // Closed on the ring this side sent on
            if (peer != null) WakeWaiter(peer, c);

            if (--c->Refs == 0) { Pmm.Free(c->Page, 1); Heap.Free(c); }
        }
    }
}
