// Handles.cs - Phase 7: ONE per-process handle table for everything a process can hold.
//
// A handle is plain data in Proc.Handles (Handles.Max entries). What a process can touch is exactly
// what is in this table, nothing else (no global path, no global id).
//
//   KFile / KDir  inline state: Gen, Start, Cur, CurIdx, Size, Pos (the old FileHandle fields)
//   KChan         Obj = Channel*, Side = 0 or 1
//   KMem          Obj = MemObj*,  Va = where this handle has it mapped (0 = not mapped)
//
// Rights only ever shrink (Transfer takes a mask). RTransfer decides whether a handle may be sent
// through a channel at all.
//
// Reference rules (RingMutex held for all of them, see Locks.cs):
//   file / dir   plain copy, nothing is shared.
//   memory       the object is counted: every handle (including one in flight inside a channel) is a ref.
//                A mapping belongs to its handle: closing the handle unmaps it, so a mapping can never
//                outlive the object.
//   channel      sending a channel end MOVES it (the sender's slot is emptied); a copy would make two
//                holders of one end and break "who is parked on this end".

using System;

unsafe struct Handle
{
    public uint Kind, Rights, Gen, Start, Cur, CurIdx, Size, Pos;   // KFile / KDir state
    public void* Obj;                                               // KChan: Channel*, KMem: MemObj*
    public ulong Va;                                                // KMem: mapped at, 0 = not mapped
    public uint Side, Pad;                                          // KChan: which end
}   // 56 bytes, no padding (Procs.Init checks this: Channels keeps handles inside messages)

static unsafe class Handles
{
    public const uint Max = 16;                                     // handles per process
    public const uint Size = 56;

    public const uint KNone = 0, KFile = 1, KDir = 2, KChan = 3, KMem = 4, KProc = 5;
    public const uint RRead = 1, RLookup = 2, RWrite = 4, RSend = 8, RRecv = 16, RTransfer = 32, RWait = 64, RKill = 128;

    public static Handle* Get(Proc* p, ulong slot)
    {
        if (p->Handles == null || slot >= Max) return null;
        Handle* h = p->Handles + slot;
        return h->Kind == KNone ? null : h;
    }

    // First free slot, or -1.
    public static int Alloc(Proc* p)
    {
        if (p->Handles == null) return -1;
        for (uint i = 0; i < Max; i++)
            if (p->Handles[i].Kind == KNone) return (int)i;
        return -1;
    }

    // RingMutex held. Drops whatever the handle holds, then clears it.
    // p == null: the handle is not in a process table (in flight in a channel), so nothing is mapped.
    // unmap == false at teardown: the address space is about to be freed, no need to unmap page by page.
    public static void Release(Proc* p, Handle* h, bool unmap)
    {
        uint k = h->Kind;
        if (k == KChan)
        {
            Channel* c = (Channel*)h->Obj;
            uint side = h->Side;
            Heap.Fill(h, 0, (ulong)sizeof(Handle));
            Channels.CloseEnd(p, c, side);                          // may free c
            return;
        }
        if (k == KMem)
        {
            MemObj* o = (MemObj*)h->Obj;
            ulong va = h->Va;
            Heap.Fill(h, 0, (ulong)sizeof(Handle));
            if (va != 0 && p != null && unmap) MemObjs.UnmapPages(p, va, o->Pages);
            MemObjs.Unref(o);                                       // may free o
            return;
        }
        if (k == KProc)
        {
            ProcRef* r = (ProcRef*)h->Obj;
            Heap.Fill(h, 0, (ulong)sizeof(Handle));
            if (p != null && r->Waiter == p) r->Waiter = null;
            ProcRefs.Unref(r);
            return;
        }
        Heap.Fill(h, 0, (ulong)sizeof(Handle));
    }

    // Thread context, takes RingMutex. For a handle the shell made and never installed.
    public static void Drop(Handle* h)
    {
        if (h->Kind == KNone) return;
        bool took = Rings.Enter();
        Release(null, h, false);
        Rings.Leave(took);
    }

    // RingMutex held (Rings.Unregister, i.e. process teardown).
    public static void CloseAll(Proc* p)
    {
        if (p->Handles == null) return;
        for (uint i = 0; i < Max; i++)
            if (p->Handles[i].Kind != KNone) Release(p, p->Handles + i, false);
    }

    // RingMutex held. Copies src into *dst (which lives inside a channel message), rights & mask.
    // memory: the object gets one more reference, owned by the copy. channel: moved, src is emptied.
    public static void Transfer(Handle* src, Handle* dst, uint mask)
    {
        Heap.Copy(dst, src, (ulong)sizeof(Handle));
        dst->Rights = src->Rights & mask;
        dst->Va = 0;
        if (src->Kind == KMem) ((MemObj*)src->Obj)->Refs++;
        else if (src->Kind == KProc) ((ProcRef*)src->Obj)->Refs++;
        else if (src->Kind == KChan) Heap.Fill(src, 0, (ulong)sizeof(Handle));
    }

    // OpClose, for every kind.
    public static int DoClose(Proc* p, ulong slot)
    {
        Handle* h = Get(p, slot);
        if (h == null) return Rings.EBadObj;
        Release(p, h, true);
        return 0;
    }

    // OpHandleInfo  A0 = slot, A1 = va of a 16-byte record { kind, rights, a, b }
    //   file: a = size   mem: a = pages, b = width | height << 16 (0 unless it is a surface)   chan: a = side
    public static int DoInfo(Proc* p, ulong slot, ulong va)
    {
        Handle* h = Get(p, slot);
        if (h == null) return Rings.EBadObj;

        uint* r = stackalloc uint[4];
        r[0] = h->Kind; r[1] = h->Rights; r[2] = 0; r[3] = 0;
        if (h->Kind == KFile) r[2] = h->Size;
        else if (h->Kind == KMem) { MemObj* o = (MemObj*)h->Obj; r[2] = o->Pages; r[3] = o->W | (o->H << 16); }
        else if (h->Kind == KChan) r[2] = h->Side;
        else if (h->Kind == KProc) { ProcRef* pr = (ProcRef*)h->Obj; r[2] = pr->Kind; r[3] = (uint)pr->Code; }   // kind: 0 running, 1 exited, 2 killed
        if (!Files.CopyOut(p->Pml4, va, (byte*)r, 16)) return Rings.EFault;
        return 0;
    }
}