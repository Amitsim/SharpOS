static unsafe class KStack
{
    public const ulong Pages = 16;               // the boot stack
    public static ulong Guard, Base, Top;

    public static bool Setup()
    {
        ulong g = 0, t = 0;
        if (!Alloc(Pages, &g, &t)) return false;
        Guard = g;
        Base = g + Pmm.PageSize;
        Top = t;
        return true;
    }

    // Allocates pages + 1 contiguous frames, unmaps the lowest as the guard.
    public static bool Alloc(ulong pages, ulong* guard, ulong* top)
    {
        ulong a = Pmm.AllocPages(pages + 1);
        if (a == 0) return false;
        if (Paging.Unmap(a) != PageResult.Ok) { Pmm.Free(a, pages + 1); return false; }
        *guard = a;
        *top = a + (pages + 1) * Pmm.PageSize;
        return true;
    }

    // The guard page MUST be mapped again before its frame goes back to Pmm,
    // otherwise whoever gets that frame next faults on it.
    public static void Free(ulong guard, ulong pages)
    {
        Paging.Map(guard, guard, PageFlags.Ram);
        Pmm.Free(guard, pages + 1);
    }
}