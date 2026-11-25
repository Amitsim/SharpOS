// Devices.cs - PCI functions that a userspace driver can be given (Phase 1 + Phase 2).
//
// A Device is one PCI endpoint function. A trusted process (init) claims it with OpDevOpen and gets a
// HandleKind.Device handle. The handle is MOVED (like a channel end) when init passes it to a driver via Spawn.
//
//   OpDevOpen  A0 = class code (24 bit: base<<16 | sub<<8 | progif) or 0xFFFFFFFF = any, A1 = index among
//              the matches, A2 = flags (0)                                            -> slot of a Dev handle
//   OpDevList  A0 = global index, A1 = va of a 32-byte record { loc, class, pciid, state, 0... }
//              loc = bus<<16 | dev<<8 | fn, state = 0 free, 1 claimed, 2 owned by the kernel,
//              3 stuck (could not be reset, never claimable again). -> 1 filled, 0 end
//              (trusted only; lets init enumerate without claiming)
//   OpDevInfo  A0 = dev slot, A1 = va of a 128-byte record { ulong loc, class, pciid, 0, BarPhys[6], BarSize[6] }
//   OpDevBar   A0 = dev slot, A1 = bar (0..5)       -> slot of a Mem handle whose frames are the BAR (UNCACHED on map)
//   OpDevCtl   A0 = dev slot, A1 = flags: 1 = memory decode, 2 = bus master (absolute: unset bits are cleared)
//   OpDmaMap   A0 = dev slot (needs Right.Dma), A1 = Mem slot (RRead|RWrite, not a BAR, not a surface),
//              A2 = va of a ulong[A3] array (may be 0 if A3 = 0), A3 = capacity of that array
//              Pins the object for this device and writes min(A3, pages) frame addresses (the addresses to give
//              the device: there is no IOMMU yet, bus address == physical address) into the array.
//              -> number of pages of the object. Pinning the same object twice is a no-op, so this is also
//              the way to fetch the list again.
//   OpDmaUnmap A0 = dev slot, A1 = Mem slot         -> 0. Drops the pin. The driver must know the device is no
//              longer using the buffer: the kernel cannot tell.
//
// Lifetime: Refs = 1 (the Dev handle) + 1 per BAR Mem object. Closing the Dev handle QUIESCES the device and
// the device is claimable again only when Refs reaches 0, so a BAR mapping can never outlive the claim.
// A BAR handle has no Transfer right for the same reason.
//
// DMA pins: a pin is a reference on the MemObj held by the DEVICE, not by the process. The kill path closes
// handles in slot order, so a Mem handle can be dropped before the Dev handle; with the pin in the Device the
// frames stay allocated until the device has been stopped. Quiesce order on close:
//     bus master + decode off  ->  reset the function  ->  only then drop the pins (outside DevMutex).
// Clearing bus master alone is not enough: the device keeps its queue addresses, and the next claimant turning
// bus master on would let it write into frames that were freed meanwhile. The reset is
//     1. FLR if the function has a PCIe capability with the FLR bit (config space is saved and restored),
//     2. else, for NVMe (01:08:02): the kernel maps BAR0 itself and writes CC.EN = 0, waits for CSTS.RDY = 0,
//     3. else the device is POISONED: it stays claimed forever and its pins are never dropped (frames leak).
//
// What the kernel refuses to hand out: bridges, display controllers, and the NVMe / xHCI controllers the kernel
// itself is using (checked at claim time).
//
// BARs are sized at the first claim (decode off, write ones, read back, restore), never at enumeration,
// because sizing a live device breaks it. BARs smaller than 4 KiB are refused: the page would be shared.
//
// NOT done yet (Phase 3): MSI-X table hiding, IRQ objects. Until the IOMMU phase a process holding
// Right.Dma / Right.Ctl can DMA over all of RAM: treat it as root.
//
// Locking: Locks.DevMutex() guards Claimed, Refs, Poisoned, the pin table and BAR sizing. It is taken inside
// Handles.Release and MemObjs.Unref. While it is held the code may take: Heap (leaf), PagingMutex (BAR0 alias for
// the NVMe reset), PCI config access, and it may SLEEP (FLR waits ~100 ms). MemObjs.Unref is never called with it held.

unsafe struct Device
{
    public uint Bus, Dev, Fn, ClassCode, PciId, Claimed, Refs, Sized;
    public uint Poisoned, PinCount;
    public ulong Alias;                     // kernel uncached mapping of BAR0 (NVMe reset fallback), 0 = none yet
    public fixed ulong BarPhys[6];
    public fixed ulong BarSize[6];
    public fixed ulong Pins[32];            // MemObj*, PinCount valid entries. 32 == Devices.MaxPins
    public uint MsixCap, MsixCount, TblBar, TblOff, PbaBar, PbaOff, MsixOn, IrqN;
    public ulong TblAlias;                  // kernel uncached mapping of the MSI-X table (made at the first bind)
    public fixed uint IrqEntry[16];         // bound table entries, IrqN valid
    public fixed uint IrqVec[16];           // their vectors
}

static unsafe class Devices
{
    public const uint Max = 64;
    public const uint MaxPins = 32;
    const uint MaxIrqs = 16;
    const uint CmdMem = 2, CmdBm = 4, CmdIntxOff = 0x400;

    static Device* table;
    static uint count;

    public static uint Count => count;

    // Thread context, after Heap.Init, Pci.Init, Paging.Init.
    public static bool Init()
    {
        table = Heap.AllocZero<Device>(Max);
        if (table == null) return false;
        count = 0;

        for (uint bus = 0; bus < 256; bus++)
            for (uint dev = 0; dev < 32; dev++)
            {
                if ((Pci.Read32(bus, dev, 0, 0) & 0xFFFF) == 0xFFFF) continue;
                uint ht = (Pci.Read32(bus, dev, 0, 0x0C) >> 16) & 0xFF;
                uint nf = (ht & 0x80) != 0 ? 8u : 1u;
                for (uint fn = 0; fn < nf; fn++)
                {
                    uint id = Pci.Read32(bus, dev, fn, 0);
                    if ((id & 0xFFFF) == 0xFFFF) continue;
                    if (((Pci.Read32(bus, dev, fn, 0x0C) >> 16) & 0x7F) != 0) continue;   // endpoints only (header type 0)
                    uint cc = Pci.Read32(bus, dev, fn, 8) >> 8;
                    if ((cc >> 16) == 0x06) continue;                                     // bridges
                    if (count >= Max) return true;

                    Device* d = table + count;
                    d->Bus = bus; d->Dev = dev; d->Fn = fn;
                    d->ClassCode = cc; d->PciId = id;
                    count++;
                }
            }
        return true;
    }

    // ------------------------------------------------------------ ownership

    static bool KernelOwns(Device* d)
    {
        if ((d->ClassCode >> 16) == 0x03) return true;                                     // display: the framebuffer lives there
        if (Nvme.PciId != 0 && Nvme.Bus == d->Bus && Nvme.Dev == d->Dev && Nvme.Fn == d->Fn) return true;
        if (Xhci.KbdActive && Xhci.Bus == d->Bus && Xhci.Dev == d->Dev && Xhci.Fn == d->Fn) return true;
        return false;
    }

    static uint State(Device* d)
    {
        if (d->Claimed != 0) return d->Poisoned != 0 ? 3u : d->Claimed;
        return KernelOwns(d) ? 2u : 0u;
    }

    // Thread context. True if a user-space driver has claimed the function.
    public static bool ClaimedAt(uint bus, uint dev, uint fn)
    {
        Mutex* m = Locks.DevMutex();
        Mutex.Acquire(m);
        bool r = false;
        for (uint i = 0; i < count; i++)
        {
            Device* d = table + i;
            if (d->Bus == bus && d->Dev == dev && d->Fn == fn) { r = d->Claimed != 0; break; }
        }
        Mutex.Release(m);
        return r;
    }
    // DevMutex held, device not claimed. Decode off while the BARs are probed, INTx masked afterwards
    // (drivers use MSI-X). Leaves memory decode and bus master OFF: the driver asks for them via DevCtl.
    static void SizeBars(Device* d)
    {
        uint b = d->Bus, dv = d->Dev, f = d->Fn;
        ulong* ph = d->BarPhys;
        ulong* sz = d->BarSize;

        uint cmd = Pci.Read32(b, dv, f, 4) & 0xFFFF;
        Pci.Write32(b, dv, f, 4, cmd & ~7u);

        for (uint i = 0; i < 6; i++)
        {
            ph[i] = 0; sz[i] = 0;
            uint off = 0x10 + i * 4;
            uint o0 = Pci.Read32(b, dv, f, off);
            if ((o0 & 1) != 0) continue;                                // I/O BAR: not supported
            bool is64 = ((o0 >> 1) & 3) == 2;
            if (is64 && i == 5) continue;
            uint o1 = is64 ? Pci.Read32(b, dv, f, off + 4) : 0u;

            Pci.Write32(b, dv, f, off, 0xFFFFFFFF);
            uint s0 = Pci.Read32(b, dv, f, off);
            uint s1 = 0xFFFFFFFF;                                       // 32-bit BAR: upper half of the mask is ones
            if (is64)
            {
                Pci.Write32(b, dv, f, off + 4, 0xFFFFFFFF);
                s1 = Pci.Read32(b, dv, f, off + 4);
            }
            Pci.Write32(b, dv, f, off, o0);
            if (is64) Pci.Write32(b, dv, f, off + 4, o1);

            bool unimplemented = (s0 & 0xFFFFFFF0u) == 0 && (!is64 || s1 == 0);
            if (!unimplemented)
            {
                ulong mask = ((ulong)s1 << 32) | (s0 & 0xFFFFFFF0u);
                sz[i] = ~mask + 1;
                ph[i] = (o0 & 0xFFFFFFF0u) | (is64 ? (ulong)o1 << 32 : 0UL);
            }
            if (is64) i++;                                              // the upper half is not a BAR of its own
        }

        Pci.Write32(b, dv, f, 4, cmd | CmdIntxOff);
        ParseMsix(d);
        d->Sized = 1;
    }

    // ------------------------------------------------------------ quiesce: stop the device for good

    // Offset of capability `id` in config space, 0 if there is none.
    static uint FindCap(Device* d, uint id)
    {
        uint b = d->Bus, dv = d->Dev, f = d->Fn;
        if (((Pci.Read32(b, dv, f, 4) >> 16) & 0x10) == 0) return 0;
        uint ptr = Pci.Read32(b, dv, f, 0x34) & 0xFC;
        for (int g = 0; g < 48 && ptr >= 0x40; g++)
        {
            uint hdr = Pci.Read32(b, dv, f, ptr);
            if ((hdr & 0xFF) == id) return ptr;
            ptr = (hdr >> 8) & 0xFC;
        }
        return 0;
    }

    // DevMutex held, decode and bus master already off. Function Level Reset. False = no FLR, or it did not work.
    // FLR puts config space back to its defaults (BARs included), so the parts we rely on are saved and restored.
    static bool Flr(Device* d)
    {
        uint b = d->Bus, dv = d->Dev, f = d->Fn;
        uint cap = FindCap(d, 0x10);                                           // PCI Express capability
        if (cap == 0) return false;
        if ((Pci.Read32(b, dv, f, cap + 4) & (1u << 28)) == 0) return false;   // Device Capabilities: FLR supported

        uint* sv = stackalloc uint[16];
        for (uint i = 0; i < 16; i++) sv[i] = Pci.Read32(b, dv, f, i * 4);
        uint devCtl = Pci.Read32(b, dv, f, cap + 8) & 0xFFFF;                  // max payload / read request size

        // let transactions that are already in flight drain (Device Status bit 5 = Transactions Pending)
        for (int i = 0; i < 10 && (Pci.Read32(b, dv, f, cap + 8) & (1u << 21)) != 0; i++) Sched.Sleep(10);

        Pci.Write32(b, dv, f, cap + 8, devCtl | (1u << 15));                   // Initiate FLR (upper half 0: status is write-1-to-clear)
        Sched.Sleep(100);                                                      // the spec gives the function 100 ms

        bool up = false;
        for (int i = 0; i < 100; i++)
        {
            if (Pci.Read32(b, dv, f, 0) == sv[0]) { up = true; break; }
            Sched.Sleep(10);
        }
        if (!up) return false;

        for (uint i = 4; i < 10; i++) Pci.Write32(b, dv, f, i * 4, sv[i]);      // BAR0..BAR5
        Pci.Write32(b, dv, f, 0x30, sv[12]);                                   // expansion ROM
        Pci.Write32(b, dv, f, 0x3C, sv[15]);                                   // interrupt line / pin
        Pci.Write32(b, dv, f, cap + 8, devCtl);                                // FLR bit off again, payload sizes back
        Pci.Write32(b, dv, f, 4, CmdIntxOff);                                  // decode and bus master stay off
        return true;
    }

    // DevMutex held, decode and bus master already off. NVMe controller reset through BAR0 (CC.EN = 0).
    // A reset controller does not touch the queues it was given until a new driver programs and enables it again.
    static bool NvmeReset(Device* d)
    {
        if (d->BarPhys[0] == 0 || d->BarSize[0] < 0x2000) return false;
        if (d->Alias == 0) d->Alias = Paging.MapMmioAlias(d->BarPhys[0], d->BarSize[0]);
        if (d->Alias == 0) return false;

        uint b = d->Bus, dv = d->Dev, f = d->Fn;
        uint cmd = Pci.Read32(b, dv, f, 4) & 0xFFFF;
        Pci.Write32(b, dv, f, 4, cmd | CmdMem);                                // BAR reachable, still no bus master

        byte* r = (byte*)d->Alias;
        bool ok = false;
        uint cap0 = *(uint*)r;
        if (cap0 != 0xFFFFFFFF)
        {
            ulong ms = (((cap0 >> 24) & 0xFF) + 1) * 500UL;
            ulong per = Apic.TscKhz != 0 ? Apic.TscKhz : 2000000UL;
            *(uint*)(r + 0x14) = 0;                                            // CC.EN = 0
            ulong s = Cpu.Rdtsc(), lim = per * ms;
            ok = true;
            while ((*(uint*)(r + 0x1C) & 1) != 0)                              // CSTS.RDY
                if (Cpu.Rdtsc() - s > lim) { ok = false; break; }
        }

        Pci.Write32(b, dv, f, 4, (cmd & ~(CmdMem | CmdBm)) | CmdIntxOff);
        return ok;
    }

    // DevMutex held. True = the device can no longer read or write memory, and what it was told is forgotten.
    static bool Quiesce(Device* d)
    {
        uint cmd = Pci.Read32(d->Bus, d->Dev, d->Fn, 4) & 0xFFFF;
        Pci.Write32(d->Bus, d->Dev, d->Fn, 4, (cmd & ~(CmdMem | CmdBm)) | CmdIntxOff);

        if (Flr(d)) return true;
        if (d->ClassCode == 0x010802 && NvmeReset(d)) return true;
        return false;
    }

    static void UnrefLocked(Device* d)
    {
        if (d->Refs != 0) d->Refs--;
        if (d->Refs == 0 && d->Poisoned == 0) d->Claimed = 0;
    }

    // A BAR Mem object was freed (MemObjs.Unref).
    public static void Unref(Device* d)
    {
        Mutex* m = Locks.DevMutex();
        Mutex.Acquire(m);
        UnrefLocked(d);
        Mutex.Release(m);
    }

    // The Dev handle was closed (Handles.Release): stop the device first, then drop the pins, then let go.
    // Thread context (it may sleep for the reset).
    public static void Close(Device* d)
    {
        ulong* drop = stackalloc ulong[32];                                    // MaxPins
        uint nd = 0;

        Mutex* m = Locks.DevMutex();
        Mutex.Acquire(m);
        bool stopped = Quiesce(d);
        MsixDown(d);
        if (stopped)
        {
            for (uint i = 0; i < d->PinCount; i++) { drop[nd++] = d->Pins[i]; d->Pins[i] = 0; }
            d->PinCount = 0;
        }
        else d->Poisoned = 1;              // pins stay: the frames must never be reused while the device may still write to them
        UnrefLocked(d);
        Mutex.Release(m);

        for (uint i = 0; i < nd; i++) MemObjs.Unref((MemObj*)drop[i]);
    }

    // ------------------------------------------------------------ MSI-X

    static bool Overlaps(ulong pg, ulong a, ulong len) => len != 0 && a < pg + 4096 && pg < a + len;

    // DevMutex held, decode off. Reads where the MSI-X table and PBA are. Unusable layouts are ignored (MsixCount = 0).
    static void ParseMsix(Device* d)
    {
        d->MsixCap = 0; d->MsixCount = 0;
        uint b = d->Bus, dv = d->Dev, f = d->Fn;
        uint cap = FindCap(d, 0x11);
        if (cap == 0) return;

        uint count = ((Pci.Read32(b, dv, f, cap) >> 16) & 0x7FF) + 1;
        uint tb = Pci.Read32(b, dv, f, cap + 4), pb = Pci.Read32(b, dv, f, cap + 8);
        uint tbar = tb & 7, pbar = pb & 7, toff = tb & ~7u, poff = pb & ~7u;
        ulong tl = (ulong)count * 16, pl = ((ulong)count + 63) / 64 * 8;
        if (tbar > 5 || pbar > 5) return;
        if (d->BarSize[tbar] == 0 || (ulong)toff + tl > d->BarSize[tbar]) return;
        if (d->BarSize[pbar] == 0 || (ulong)poff + pl > d->BarSize[pbar]) return;

        d->MsixCap = cap; d->MsixCount = count;
        d->TblBar = tbar; d->TblOff = toff; d->PbaBar = pbar; d->PbaOff = poff;
    }

    static void MsixMaskAll(Device* d)
    {
        byte* t = (byte*)d->TblAlias;
        for (uint i = 0; i < d->MsixCount; i++) *(uint*)(t + i * 16 + 12) = 1;
    }

    // DevMutex held. Programs table entry `entry` for `vec` (fixed delivery to the BSP) and unmasks it.
    // Memory decode is turned on for the duration if the driver has not done it yet; bus master is never touched.
    static bool MsixProgram(Device* d, uint entry, uint vec)
    {
        uint b = d->Bus, dv = d->Dev, f = d->Fn, cap = d->MsixCap;
        uint cmd = Pci.Read32(b, dv, f, 4) & 0xFFFF;
        Pci.Write32(b, dv, f, 4, cmd | CmdMem | CmdIntxOff);

        if (d->TblAlias == 0)
            d->TblAlias = Paging.MapMmioAlias(d->BarPhys[d->TblBar] + d->TblOff, (ulong)d->MsixCount * 16);
        bool ok = d->TblAlias != 0;
        if (ok)
        {
            uint h0 = Pci.Read32(b, dv, f, cap);
            uint ctl = h0 >> 16;
            if (d->MsixOn == 0)                                     // first bind: enable with everything masked
            {
                Pci.Write32(b, dv, f, cap, (h0 & 0xFFFF) | ((ctl | 0xC000u) << 16));
                MsixMaskAll(d);
                d->MsixOn = 1;
            }
            uint* e = (uint*)(d->TblAlias + (ulong)entry * 16);
            e[3] = 1;                                               // masked while we change it
            e[0] = 0xFEE00000u | (Apic.Id << 12);
            e[1] = 0;
            e[2] = vec;
            e[3] = 0;

            h0 = Pci.Read32(b, dv, f, cap);
            ctl = h0 >> 16;
            Pci.Write32(b, dv, f, cap, (h0 & 0xFFFF) | (((ctl | 0x8000u) & ~0x4000u) << 16));   // enable, unmask the function
        }
        Pci.Write32(b, dv, f, 4, cmd | CmdIntxOff);
        return ok;
    }

    // DevMutex held, after Quiesce: mask every entry, MSI-X off, release the vectors.
    static void MsixDown(Device* d)
    {
        if (d->MsixOn != 0 && d->TblAlias != 0)
        {
            uint b = d->Bus, dv = d->Dev, f = d->Fn, cap = d->MsixCap;
            uint cmd = Pci.Read32(b, dv, f, 4) & 0xFFFF;            // decode and bus master are off here
            Pci.Write32(b, dv, f, 4, cmd | CmdMem | CmdIntxOff);
            MsixMaskAll(d);
            uint h0 = Pci.Read32(b, dv, f, cap);
            Pci.Write32(b, dv, f, cap, (h0 & 0xFFFF) | (((h0 >> 16) & ~0xC000u) << 16));
            Pci.Write32(b, dv, f, 4, cmd | CmdIntxOff);
        }
        d->MsixOn = 0;
        for (uint i = 0; i < d->IrqN; i++) Irqs.Free(Irqs.ByVec(d->IrqVec[i]));
        d->IrqN = 0;
    }

    // ------------------------------------------------------------ OpIrqBind

    public static int DoIrqBind(Proc* p, ulong devSlot, ulong entry)
    {
        if (p->Handles == null) return Rings.EInval;
        int err = 0;
        Device* d = Get(p, devSlot, Right.Irq, &err);
        if (d == null) return err;
        if (entry > 2047) return Rings.ERange;
        int slot = Handles.Alloc(p);
        if (slot < 0) return Rings.EBusy;

        Mutex* m = Locks.DevMutex();
        Mutex.Acquire(m);
        int r = IrqBindLocked(p, d, (uint)entry, slot);
        Mutex.Release(m);
        return r;
    }

    static int IrqBindLocked(Proc* p, Device* d, uint entry, int slot)
    {
        if (!Apic.Active || !Sched.Ready || d->MsixCount == 0) return Rings.ENoEnt;
        if (entry >= d->MsixCount) return Rings.ERange;
        if (d->IrqN >= MaxIrqs) return Rings.EFull;
        for (uint i = 0; i < d->IrqN; i++)
            if (d->IrqEntry[i] == entry) return Rings.EBusy;

        IrqObj* o = Irqs.Alloc(d, entry);
        if (o == null) return Rings.EFull;                          // pool of 64 vectors is empty
        if (!MsixProgram(d, entry, o->Vec)) { Irqs.Free(o); return Rings.EIo; }

        d->IrqEntry[d->IrqN] = entry;
        d->IrqVec[d->IrqN] = o->Vec;
        d->IrqN++;

        Handle* h = p->Handles + slot;
        h->Obj = o;
        h->Gen = o->Gen;
        h->Va = 0;
        h->Rights = Right.Wait | Right.Irq;                         // no Transfer: the binding belongs to the device
        h->Kind = HandleKind.Irq;                                   // last
        return slot;
    }

    // ------------------------------------------------------------ ring ops

    public static int DoList(Proc* p, ulong index, ulong va)
    {
        if (p->Trusted == 0) return Rings.ENoCap;
        if (index >= count) return 0;
        if (!Files.UserWritable(p->Pml4, va, 32)) return Rings.EFault;

        Device* d = table + index;
        uint* rec = stackalloc uint[8];
        for (int i = 0; i < 8; i++) rec[i] = 0;
        rec[0] = (d->Bus << 16) | (d->Dev << 8) | d->Fn;
        rec[1] = d->ClassCode;
        rec[2] = d->PciId;
        rec[3] = State(d);
        if (!Files.CopyOut(p->Pml4, va, (byte*)rec, 32)) return Rings.EFault;
        return 1;
    }

    public static int DoOpen(Proc* p, ulong cls, ulong index, ulong flags)
    {
        if (p->Trusted == 0) return Rings.ENoCap;
        if (p->Handles == null || flags != 0) return Rings.EInval;
        int slot = Handles.Alloc(p);
        if (slot < 0) return Rings.EBusy;

        Mutex* m = Locks.DevMutex();
        Mutex.Acquire(m);
        int r = OpenLocked(p, cls, index, slot);
        Mutex.Release(m);
        return r;
    }

    static int OpenLocked(Proc* p, ulong cls, ulong index, int slot)
    {
        ulong n = 0;
        for (uint i = 0; i < count; i++)
        {
            Device* d = table + i;
            if (cls != 0xFFFFFFFFUL && d->ClassCode != (uint)cls) continue;
            if (n++ != index) continue;

            if (State(d) != 0) return Rings.EBusy;
            if (d->Sized == 0) SizeBars(d);
            d->Claimed = 1;
            d->Refs = 1;
            d->PinCount = 0;

            Handle* h = p->Handles + slot;
            h->Obj = d;
            h->Va = 0;
            h->Rights = Right.Map | Right.Dma | Right.Irq | Right.Ctl | Right.Transfer;
            h->Kind = HandleKind.Device;                                  // last
            return slot;
        }
        return Rings.ENoEnt;
    }

    static Device* Get(Proc* p, ulong slot, Right need, int* err)
    {
        if (!Handles.TryGet(p, slot, out Handle* h)) { *err = Rings.EBadObj; return null; }
        if (!h->Is(HandleKind.Device)) { *err = Rings.EType; return null; }
        if (!h->Has(need)) { *err = Rings.ENoCap; return null; }
        return (Device*)h->Obj;
    }

    public static int DoInfo(Proc* p, ulong slot, ulong va)
    {
        int err = 0;
        Device* d = Get(p, slot, Right.Map, &err);
        if (d == null) return err;
        if (!Files.UserWritable(p->Pml4, va, 128)) return Rings.EFault;

        ulong* r = stackalloc ulong[16];
        for (int i = 0; i < 16; i++) r[i] = 0;
        r[0] = (ulong)((d->Bus << 16) | (d->Dev << 8) | d->Fn);
        r[1] = d->ClassCode;
        r[2] = d->PciId;
        ulong* ph = d->BarPhys;
        ulong* sz = d->BarSize;
        for (int i = 0; i < 6; i++) { r[4 + i] = ph[i]; r[10 + i] = sz[i]; }

        if (!Files.CopyOut(p->Pml4, va, (byte*)r, 128)) return Rings.EFault;
        return 0;
    }

    public static int DoBar(Proc* p, ulong slot, ulong bar)
    {
        if (p->Handles == null) return Rings.EInval;
        int err = 0;
        Device* d = Get(p, slot, Right.Map, &err);
        if (d == null) return err;
        if (bar > 5) return Rings.ERange;

        ulong phys = d->BarPhys[bar];
        ulong size = d->BarSize[bar];
        if (phys == 0 || size == 0) return Rings.ENoEnt;
        if (size < 4096 || (phys & 0xFFF) != 0) return Rings.ERange;           // would share a page with something else
        ulong pages = (size + 4095) >> 12;
        if (pages > MemObjs.MaxPages) return Rings.E2Big;

        int ns = Handles.Alloc(p);
        if (ns < 0) return Rings.EBusy;

        if (!Heap.TryAllocZero(out MemObj* o)) return Rings.ENoMem;
        if (!Heap.TryAlloc(pages, out o->Frames)) { Heap.Free(o); return Rings.ENoMem; }
        ulong tl = (ulong)d->MsixCount * 16, pl = ((ulong)d->MsixCount + 63) / 64 * 8;
        for (ulong i = 0; i < pages; i++)
        {
            ulong lo = i * 4096;
            bool hole = d->MsixCount != 0 &&
                ((bar == d->TblBar && Overlaps(lo, d->TblOff, tl)) || (bar == d->PbaBar && Overlaps(lo, d->PbaOff, pl)));
            o->Frames[i] = hole ? 0UL : phys + lo;                      // 0 = not mappable: touching it kills the process
        }
        o->Pages = (uint)pages;
        o->Refs = 1;
        o->Mmio = 1;
        o->Dev = d;
        o->OwnerId = 0;                                                        // not charged to anybody's quota

        Mutex* m = Locks.DevMutex();
        Mutex.Acquire(m);
        d->Refs++;
        Mutex.Release(m);

        Handle* h = p->Handles + ns;
        h->Obj = o;
        h->Va = 0;
        h->Rights = Right.Read | Right.Write | Right.Map;                      // no Transfer: see header
        h->Kind = HandleKind.Mem;                                              // last
        return ns;
    }

    public static int DoCtl(Proc* p, ulong slot, ulong flags)
    {
        int err = 0;
        Device* d = Get(p, slot, Right.Ctl, &err);
        if (d == null) return err;
        if ((flags & ~3UL) != 0) return Rings.EInval;

        Mutex* m = Locks.DevMutex();
        Mutex.Acquire(m);
        uint cmd = Pci.Read32(d->Bus, d->Dev, d->Fn, 4) & 0xFFFF;
        cmd = (cmd & ~(CmdMem | CmdBm)) | CmdIntxOff;
        if ((flags & 1) != 0) cmd |= CmdMem;
        if ((flags & 2) != 0) cmd |= CmdBm;
        Pci.Write32(d->Bus, d->Dev, d->Fn, 4, cmd);                            // upper half 0: status bits are write-1-to-clear
        Mutex.Release(m);
        return 0;
    }

    // ------------------------------------------------------------ DMA

    // The Mem handle of a DMA request, checked. Null + *err on failure.
    static MemObj* DmaObject(Proc* p, ulong memSlot, int* err)
    {
        if (!Handles.TryGet(p, memSlot, out Handle* h)) { *err = Rings.EBadObj; return null; }
        if (!h->Is(HandleKind.Mem)) { *err = Rings.EType; return null; }
        if (!h->Has(Right.Read | Right.Write)) { *err = Rings.ENoCap; return null; }     // a device may do both
        MemObj* o = (MemObj*)h->Obj;
        if (o->Mmio != 0 || o->W != 0) { *err = Rings.EInval; return null; }            // no BARs (peer-to-peer), no surfaces
        return o;
    }

    public static int DoDma(Proc* p, ulong devSlot, ulong memSlot, ulong va, ulong cap)
    {
        if (p->Handles == null) return Rings.EInval;
        int err = 0;
        Device* d = Get(p, devSlot, Right.Dma, &err);
        if (d == null) return err;
        MemObj* o = DmaObject(p, memSlot, &err);
        if (o == null) return err;

        ulong n = cap < o->Pages ? cap : o->Pages;
        if (n != 0 && !Files.UserWritable(p->Pml4, va, n * 8)) return Rings.EFault;

        Mutex* m = Locks.DevMutex();
        Mutex.Acquire(m);
        bool have = false;
        for (uint i = 0; i < d->PinCount; i++)
            if (d->Pins[i] == (ulong)o) { have = true; break; }
        if (!have)
        {
            if (d->PinCount >= MaxPins) { Mutex.Release(m); return Rings.EFull; }
            Cpu.Xadd(&o->Refs, 1u);                                            // the pin's reference
            d->Pins[d->PinCount++] = (ulong)o;
        }
        Mutex.Release(m);

        // frames are physical addresses, which is what the device needs while there is no IOMMU
        if (n != 0 && !Files.CopyOut(p->Pml4, va, (byte*)o->Frames, n * 8)) return Rings.EFault;
        return (int)o->Pages;
    }

    public static int DoDmaUnmap(Proc* p, ulong devSlot, ulong memSlot)
    {
        if (p->Handles == null) return Rings.EInval;
        int err = 0;
        Device* d = Get(p, devSlot, Right.Dma, &err);
        if (d == null) return err;
        MemObj* o = DmaObject(p, memSlot, &err);
        if (o == null) return err;

        bool found = false;
        Mutex* m = Locks.DevMutex();
        Mutex.Acquire(m);
        for (uint i = 0; i < d->PinCount; i++)
        {
            if (d->Pins[i] != (ulong)o) continue;
            d->Pins[i] = d->Pins[d->PinCount - 1];
            d->Pins[d->PinCount - 1] = 0;
            d->PinCount--;
            found = true;
            break;
        }
        Mutex.Release(m);

        if (!found) return Rings.ENoEnt;
        MemObjs.Unref(o);                                                      // the handle still holds its own reference
        return 0;
    }
}