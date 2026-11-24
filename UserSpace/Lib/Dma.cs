using System;

namespace UserSpace;

// Driver kit, layer 1: DMA buffers.
// A DmaBuf is one physically contiguous Mem object that is zeroed, mapped into this process and pinned for a
// device. Va is for the CPU, Bus is what you write into device registers and descriptors (page aligned).
// There is no IOMMU yet, so Bus is the physical address. x86 DMA is cache coherent: no flushes are needed,
// only Sys.Barrier() between filling a descriptor and telling the device about it.

public unsafe struct DmaBuf
{
    public int Handle;
    public uint Pages;
    public byte* Va;
    public ulong Bus;
}

public static unsafe class Dma
{
    const ulong Base = Abi.MapLow + (1UL << 32);      // above the BAR mapping at MapLow
    static ulong used;                                // bytes of address space handed out so far

    // dev = slot of the Dev handle. b is filled on success and cleared on failure.
    public static Err Alloc(int dev, uint pages, DmaBuf* b)
    {
        b->Handle = -1; b->Pages = 0; b->Va = null; b->Bus = 0;
        if (pages == 0) return (Err)Abi.EInval;

        int h = Sys.MemCreate(pages, true);
        if (h < 0) return (Err)h;

        ulong va = Base + used;
        int rc = Sys.MemMap(h, va, true);
        if (rc < 0) { Sys.Close(h); return (Err)rc; }

        ulong bus = 0;
        rc = Sys.DmaMap(dev, h, &bus, 1);                 // contiguous: the first frame is the whole story
        if (rc < 0) { Sys.Close(h); return (Err)rc; }
        if ((uint)rc != pages || bus == 0) { Sys.DmaUnmap(dev, h); Sys.Close(h); return Err.Device; }

        used += (ulong)pages * 4096;
        b->Handle = h; b->Pages = pages; b->Va = (byte*)va; b->Bus = bus;
        return Err.Ok;
    }

    // Only when the device is certainly not using the buffer any more.
    public static void Free(int dev, DmaBuf* b)
    {
        if (b->Pages == 0) return;
        Sys.DmaUnmap(dev, b->Handle);
        Sys.Close(b->Handle);                             // unmaps it too
        b->Pages = 0; b->Handle = -1; b->Va = null; b->Bus = 0;
    }

    public static void Zero(byte* p, ulong n)
    {
        ulong w = n / 8;
        ulong* q = (ulong*)p;
        for (ulong i = 0; i < w; i++) q[i] = 0;
        for (ulong i = w * 8; i < n; i++) p[i] = 0;
    }
}