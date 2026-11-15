// Surfaces.cs - Phase 4d: off-screen pixel buffers a process draws into with plain stores.
//
// A surface is W x H x 4 bytes (tight pitch = W * 4), physically contiguous, mapped User|Write
// (owned = false) at Va(slot) in the process. Pixels use the framebuffer's native format
// (Info.PixelFormat), so OpPresent is a straight row copy.
//
// OpPresent (A0 = slot, A1 = sy<<32 | sx, A2 = h<<32 | w, A3 = dy<<32 | dx):
//   the SOURCE rect must lie inside the surface (else rejected), the DESTINATION is clamped to the
//   screen (partly or fully off-screen is fine, never an error).
//
// Locking: everything runs under RingMutex. Create/Destroy from the shell use the wrappers.

unsafe struct Surf { public ulong Phys; public uint W, H, Pages, Used; }

static unsafe class Surfaces
{
    public const uint Max = 2;                               // surfaces per process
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
        if (p->Surfs == null || w == 0 || h == 0 || w > 4096 || h > 4096) return Rings.EInval;
        ulong pages = (w * h * 4 + 4095) / 4096;
        if (pages > MaxPages) return Rings.E2Big;

        uint slot = 0;
        while (slot < Max && p->Surfs[slot].Used != 0) slot++;
        if (slot == Max) return Rings.EBusy;

        ulong ph = Pmm.AllocPages(pages);
        if (ph == 0) return Rings.ENoMem;
        Pmm.Zero(ph, pages);

        ulong va = Va(slot);
        for (ulong i = 0; i < pages; i++)
        {
            if (Paging.MapUser(p->Pml4, va + i * 4096, ph + i * 4096, true, false) == PageResult.Ok) continue;
            for (ulong j = 0; j < i; j++) Paging.Unmap(p->Pml4, va + j * 4096);
            Pmm.Free(ph, pages);
            return Rings.ENoMem;
        }

        Surf* s = p->Surfs + slot;
        s->Phys = ph; s->W = (uint)w; s->H = (uint)h; s->Pages = (uint)pages; s->Used = 1;
        return (int)slot;
    }

    // RingMutex held.
    public static int DestroyLocked(Proc* p, ulong slot)
    {
        if (p->Surfs == null || slot >= Max || p->Surfs[slot].Used == 0) return Rings.EBadObj;
        Surf* s = p->Surfs + slot;
        ulong va = Va((uint)slot);
        for (ulong i = 0; i < s->Pages; i++) Paging.Unmap(p->Pml4, va + i * 4096);
        Pmm.Free(s->Phys, s->Pages);
        s->Used = 0; s->Phys = 0;
        return 0;
    }

    // RingMutex held (Rings.Unregister). The address space is about to be freed, so no unmapping.
    public static void DetachAll(Proc* p)
    {
        if (p->Surfs == null) return;
        for (uint i = 0; i < Max; i++)
        {
            Surf* s = p->Surfs + i;
            if (s->Used == 0) continue;
            Pmm.Free(s->Phys, s->Pages);
            s->Used = 0; s->Phys = 0;
        }
    }

    // OpPresent, worker thread. The SQE is already a private copy.
    public static int Present(Proc* p, Sqe* e)
    {
        if (p->Surfs == null || e->A0 >= Max || p->Surfs[e->A0].Used == 0) return Rings.EBadObj;
        Surf* s = p->Surfs + e->A0;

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

        uint* src = (uint*)(s->Phys + sy * s->W * 4 + sx * 4);
        Gfx.Blit((int)dx, (int)dy, (int)w, (int)h, src, s->W);
        return 0;
    }
}
