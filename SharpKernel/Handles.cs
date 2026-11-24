// Handles.cs - ONE per-process handle table for everything a process can hold.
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

enum HandleKind : uint { None = 0, File = 1, Dir = 2, Channel = 3, Mem = 4, Process = 5, Device = 6, Irq = 7 }

enum Right : uint
{
    None = 0, Read = 1, Lookup = 2, Write = 4, Send = 8,
    Recv = 16, Transfer = 32, Wait = 64, Kill = 128,
    Map = 256, Dma = 512, Irq = 1024, Ctl = 2048,
    All = 0xFFFFFFFFu
}

unsafe struct Handle
{
    public HandleKind Kind;
    public Right Rights;
    public uint Gen, Start, Cur, CurIdx, Size, Pos;                 // File / Dir state
    public void* Obj;                                               // Chan: Channel*, Mem: MemObj*, Proc: ProcRef*
    public ulong Va;                                                // Mem: mapped at, 0 = not mapped
    public uint Side, Pad;                                          // Chan: which end

    public bool Is(HandleKind kind) => Kind == kind;
    public bool Has(Right rights) => (Rights & rights) == rights;
}   // 56 bytes, no padding (Procs.Init checks this: Channels keeps handles inside messages)

static unsafe class Handles
{
    public const uint Max = 64;                                     // handles per process
    public const uint Size = 56;

    public static bool TryGet(Proc* p, ulong slot, out Handle* handle)
    {
        if (p->Handles == null || slot >= Max)
        {
            handle = null;
            return false;
        }

        Handle* h = p->Handles + slot;
        if (h->Is(HandleKind.None))
        {
            handle = null;
            return false;
        }

        handle = h;
        return true;
    }

    public static Handle* Get(Proc* p, ulong slot)
    {
        return TryGet(p, slot, out Handle* h) ? h : null;
    }

    // First free slot, or -1.
    public static int Alloc(Proc* p)
    {
        if (p->Handles == null) 
            return -1;

        for (uint i = 0; i < Max; i++)
            if (p->Handles[i].Is(HandleKind.None)) 
                return (int)i;

        return -1;
    }

    // RingMutex held. Drops whatever the handle holds, then clears it.
    // p == null: the handle is not in a process table (in flight in a channel), so nothing is mapped.
    // unmap == false at teardown: the address space is about to be freed, no need to unmap page by page.
    public static void Release(Proc* p, Handle* h, bool unmap)
    {
        HandleKind k = h->Kind;
        if (k == HandleKind.Channel)
        {
            Channel* c = (Channel*)h->Obj;
            uint side = h->Side;
            Heap.Fill(h, 0, (ulong)sizeof(Handle));
            Channels.CloseEnd(p, c, side);                          // may free c
            return;
        }
        if (k == HandleKind.Mem)
        {
            MemObj* o = (MemObj*)h->Obj;
            ulong va = h->Va;
            Heap.Fill(h, 0, (ulong)sizeof(Handle));
            if (va != 0 && p != null && unmap) 
                MemObjs.UnmapPages(p, va, o->Pages);
            MemObjs.Unref(o);                                       // may free o
            return;
        }
        if (k == HandleKind.Process)
        {
            ProcRef* r = (ProcRef*)h->Obj;
            Heap.Fill(h, 0, (ulong)sizeof(Handle));
            ProcRefs.Detach(p, r);
            return;
        }
        if (k == HandleKind.Device)
        {
            Device* d = (Device*)h->Obj;
            Heap.Fill(h, 0, (ulong)sizeof(Handle));
            Devices.Close(d);                                       // quiesce first, claimable again when Refs hits 0
            return;
        }
        if (k == HandleKind.Irq)
        {
            IrqObj* o = (IrqObj*)h->Obj;
            Heap.Fill(h, 0, (ulong)sizeof(Handle));
            Irqs.CloseHandle(p, o);                                 // only drops the waiter: the binding belongs to the device
            return;
        }
        Heap.Fill(h, 0, (ulong)sizeof(Handle));
    }

    // Thread context, takes RingMutex. For a handle the shell made and never installed.
    public static void Drop(Handle* h)
    {
        if (!h->Is(HandleKind.None)) Release(null, h, unmap: false);
    }

    // RingMutex held (Rings.Unregister, i.e. process teardown).
    public static void CloseAll(Proc* p)
    {
        if (p->Handles == null) return;
        for (uint i = 0; i < Max; i++)
            if (!p->Handles[i].Is(HandleKind.None)) Release(p, p->Handles + i, unmap: false);
    }

    // RingMutex held. Copies src into *dst (which lives inside a channel message), rights & mask.
    // memory: the object gets one more reference, owned by the copy. channel: moved, src is emptied.
    public static void Transfer(Handle* src, Handle* dst, Right mask)
    {
        Heap.Copy(dst, src, (ulong)sizeof(Handle));
        *dst = *src with { Rights = src->Rights & mask, Va = 0 };

        switch (src->Kind)
        {
            case HandleKind.Mem:
                Cpu.Xadd(&((MemObj*)src->Obj)->Refs, 1u);
                break;

            case HandleKind.Process:
                Cpu.Xadd(&((ProcRef*)src->Obj)->Refs, 1u);
                break;

            case HandleKind.Channel:
                Heap.Fill(src, 0, (ulong)sizeof(Handle));
                break;

            case HandleKind.Device:
                Heap.Fill(src, 0, (ulong)sizeof(Handle));
                break;
        }
    }

    // OpClose, for every kind.
    public static int DoClose(Proc* p, ulong slot)
    {
        Handle* h = Get(p, slot);
        if (h == null)
            return Rings.EBadObj;

        Release(p, h, unmap: true);
        return 0;
    }

    // OpHandleInfo  A0 = slot, A1 = va of a 16-byte record { kind, rights, a, b }
    //   file: a = size   mem: a = pages, b = width | height << 16 (0 unless it is a surface)   chan: a = side
    public static int DoInfo(Proc* p, ulong slot, ulong va)
    {
        Handle* h = Get(p, slot);
        if (h == null)
            return Rings.EBadObj;

        uint* r = stackalloc uint[4];
        r[0] = (uint)h->Kind;
        r[1] = (uint)h->Rights;
        r[2] = 0;
        r[3] = 0;

        switch (h->Kind)
        {
            case HandleKind.File:
                r[2] = h->Size;
                break;

            case HandleKind.Mem:
                MemObj* o = (MemObj*)h->Obj;
                r[2] = o->Pages;
                r[3] = o->W | (o->H << 16);
                break;

            case HandleKind.Channel:
                r[2] = h->Side;
                break;

            case HandleKind.Process:
                ProcRef* pr = (ProcRef*)h->Obj;
                r[2] = pr->Kind;        // 0 running, 1 exited, 2 killed
                r[3] = (uint)pr->Code;
                break;

            case HandleKind.Device:
                Device* dv = (Device*)h->Obj;
                r[2] = (dv->Bus << 16) | (dv->Dev << 8) | dv->Fn;
                r[3] = dv->ClassCode;
                break;

            case HandleKind.Irq:
                IrqObj* io = (IrqObj*)h->Obj;
                r[2] = io->Vec; r[3] = io->Pending;
                break;
        }

        if (!Files.CopyOut(p->Pml4, va, (byte*)r, 16))
            return Rings.EFault;

        return 0;
    }
}