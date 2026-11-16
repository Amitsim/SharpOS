// Surfaces.cs - Phase 4d, rebuilt on memory objects (Phase 7).
//
// A surface is a memory object that is physically contiguous, has W x H set (tight pitch = W * 4) and is
// mapped User|Write|NX by the kernel at Va(slot) in the process. It is an ordinary handle: it can be sent
// through a channel (a compositor receives it and presents it), closed with OpClose, and its pages are
// charged to the creator's quota like any other memory object. Pixels use the framebuffer's native format
// (Info.PixelFormat), so OpPresent is a straight row copy.
//
// OpPresent (A0 = slot, A1 = sy<<32 | sx, A2 = h<<32 | w, A3 = dy<<32 | dx):
//   the SOURCE rect must lie inside the surface (else rejected), the DESTINATION is clamped to the
//   screen (partly or fully off-screen is fine, never an error).
//
// Locking: everything runs under RingMutex. Create from the shell/tests uses the wrapper.

static unsafe class Surfaces
{
    public const ulong BaseVa = Rings.SysVa + 0x1000000;     // slot i at BaseVa + i * Stride
    public const ulong Stride = 0x1000000;                   // 16 MiB of address space per slot
    const ulong MaxPages = 4096;                             // 16 MiB of pixels

    public static ulong Va(uint slot) => BaseVa + (ulong)slot * Stride;

    // Thread context (shell, tests). Returns the slot, or a negative Rings.E* code.
    public static int Create(Proc* p, ulong w, ulong h)
    {
        Mutex* m = Locks.RingMutex();
        Mutex.Acquire(m);
        int r = CreateLocked(p, w, h);
        Mutex.Release(m);
        return r;
    }

    // RingMutex held (the worker's OpSurfCreate calls this directly).
    public static int CreateLocked(Proc* p, ulong w, ulong h)
    {
        if (p->Handles == null || w == 0 || h == 0 || w > 4096 || h > 4096) return Rings.EInval;
        ulong pages = (w * h * 4 + 4095) / 4096;
        if (pages > MaxPages) return Rings.E2Big;

        int slot = Handles.Alloc(p);
        if (slot < 0) return Rings.EBusy;

        int err = 0;
        MemObj* o = MemObjs.Create(p, pages, true, &err);
        if (o == null) return err;
        o->W = (uint)w;
        o->H = (uint)h;

        ulong va = Va((uint)slot);
        if (!MemObjs.MapPages(p, o, va, true)) { MemObjs.Unref(o); return Rings.ENoMem; }

        Handle* hd = p->Handles + slot;
        hd->Obj = o;
        hd->Va = va;
        hd->Rights = Handles.RRead | Handles.RWrite | Handles.RTransfer;
        hd->Kind = Handles.KMem;                                    // last
        return slot;
    }

    // RingMutex held. OpSurfDestroy: close, but only if it really is a surface.
    public static int DestroyLocked(Proc* p, ulong slot)
    {
        Handle* h = Handles.Get(p, slot);
        if (h == null) return Rings.EBadObj;
        if (h->Kind != Handles.KMem || ((MemObj*)h->Obj)->W == 0) return Rings.EType;
        Handles.Release(p, h, true);
        return 0;
    }

    // OpPresent, worker thread. The SQE is already a private copy.
    public static int Present(Proc* p, Sqe* e)
    {
        Handle* hd = Handles.Get(p, e->A0);
        if (hd == null) return Rings.EBadObj;
        if (hd->Kind != Handles.KMem) return Rings.EType;
        MemObj* s = (MemObj*)hd->Obj;
        if (s->W == 0 || s->Contig == 0) return Rings.EType;       // not a surface
        if ((hd->Rights & Handles.RRead) == 0) return Rings.ENoCap;

        ulong sx = (uint)e->A1, sy = e->A1 >> 32;
        ulong w = (uint)e->A2, h = e->A2 >> 32;
        ulong dx = (uint)e->A3, dy = e->A3 >> 32;

        // source: no overflow possible, every term is below 2^32
        if (sx > s->W || sy > s->H || w > s->W - sx || h > s->H - sy) return Rings.ERange;

        // destination: clamp to the screen
        ulong sw = Gfx.ScreenWidth(), sh = Gfx.ScreenHeight();
        if (dx >= sw || dy >= sh || w == 0 || h == 0) return 0;
        if (w > sw - dx) w = sw - dx;
        if (h > sh - dy) h = sh - dy;

        uint* src = (uint*)(s->Frames[0] + sy * s->W * 4 + sx * 4);
        Gfx.Blit((int)dx, (int)dy, (int)w, (int)h, src, s->W);
        return 0;
    }
}