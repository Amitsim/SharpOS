static unsafe class KStack
{
    public const ulong Pages = 16;
    public static ulong Guard, Base, Top;

    public static bool Setup()
    {
        ulong a = Pmm.AllocPages(Pages + 1);
        if (a == 0) return false;
        Guard = a;                         // lowest page: stays allocated but unmapped
        Base = a + Pmm.PageSize;
        Top = a + (Pages + 1) * Pmm.PageSize;
        return Paging.Unmap(Guard) == PageResult.Ok;
    }
}