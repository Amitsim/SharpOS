#if !USERDISK
// Nvme.cs - NVMe driver with an ASYNCHRONOUS I/O queue.
//
// Admin queue: polled, one command at a time. Only used during Init().
// I/O queue (QID 1): up to Slots commands in flight at once.
//
//   SubmitIo()     builds an SQE, rings the SQ doorbell and returns. It only sleeps if all slots are busy.
//   DrainLocked()  retires finished commands from the CQ. Called from the MSI-X handler (OnIrq), from a
//                  waiter that is polling (no MSI-X), and from Tick() (safety net + timeout).
//   WaitGroup(g)   sleeps until every command of group g is done. The interrupt wakes it.
//
// A "group" is whatever the caller waits for as one unit: one cache line (groups 0..Lines-1), the write
// staging buffer (GStage) or a synchronous one-off command (GMisc).
//
// Locking:
//   Locks.NvmeQueue()->Guard (spinlock, IF off while held) protects the slot table, SQ tail, CQ head/phase,
//   inflight, gpend[] and gerr[]. It is also the lock of the WaitQueue the waiters sleep on.
//   NvmeMutex (sleeping mutex) still serialises the thread-level state: cache tags/stamps, the staging
//   buffer, the bounce page, Init. It is held while a thread sleeps for I/O, which is fine for a mutex.
//   Lock order: ... -> FatMutex -> NvmeMutex -> HeapMutex ; Guard is a leaf (nothing is taken inside it).
//
// Nothing here can modify the disk unless armed. SubmitIo() and Cmd() panic on any opcode outside a whitelist:
//     admin queue : Identify (06), Set Features (09), Create IO CQ (05), Create IO SQ (01)
//     I/O queue   : Read (02); Write (01) and Flush (00) only while a partition is armed (EnableWrites)
// and WriteBytes checks every write against the armed LBA range before it is queued.
//
// Completion path: MSI-X table entry 1 -> vector Cpu.VecNvme (52) on the BSP. If the device has no usable
// MSI-X (table not in BAR0, fewer than 2 vectors, no APIC), waiters poll the CQ themselves. Either way
// queue depth is > 1. MSI (non-X) is not implemented.
//
// Needs Paging.Init() (so after ExitBootServices), Locks.Init() and the scheduler. Init() resets the
// controller (CC.EN = 0 then 1): that clears queue state, it does not touch stored data.
// Thread context only (Pmm/Heap/Paging are used, the mutex may sleep).

static unsafe class Nvme
{
    public static bool Ready;                  // admin + I/O queues exist, reads work
    public static uint Err, LastStatus;        // LastStatus = SCT << 8 | SC of the last failed command (0xFFF = timeout)
    public static uint Index;                  // which controller (n-th, class 01:08:02) is initialised
    public static uint Bus, Dev, Fn, PciId;
    public static ulong Bar, BarSize;
    public static uint Version, Mqes, Dstrd, Timeout500, Mdts, Nn;
    public static uint Nsid, LbaSize;
    public static ulong NsLbas;
    public static ulong Commands, Reads, BytesRead;
    public static uint RaidSeen;               // 01:04 controllers seen by the last PCI walk (BIOS hint)
    public static uint Result;                 // DW0 of the last admin completion
    public static byte* Model, Serial, Firmware;
    public static ulong Irqs, Strays, PeakInflight;
    public static bool IrqMode => irqMode;
    public static bool Busy => inflight != 0;

    struct Q { public ulong Sq, Cq; public uint Size, Tail, Head, Phase, Id; }

    // One command in flight. State: 0 free, 1 in flight, 2 abandoned after a timeout (until the next Init).
    struct Req { public uint State, Cid, Group, Status; public ulong Tick; }

    static byte* regs;
    static uint stride;                        // doorbell stride in bytes
    static bool up;                            // controller enabled and not timed out
    static ulong pgQ, pgAsq, pgAcq, pgIsq, pgIcq, pgData, pgInfo;
    static Q* adm;
    static Q* io;
    static uint nextCid;                       // admin command ids
    const uint LineBytes = 65536, Lines = 16;
    static ulong cacheBase;                    // Lines * LineBytes, physically contiguous (identity-mapped)
    static ulong* ctag;                        // line index + 1, 0 = empty
    static ulong* cuse;                        // LRU stamp
    static uint* clen;                         // valid bytes in the line (last line of the disk can be short)
    static ulong useTick, maxCmd;
    public static ulong CacheHits, CacheMisses;

    // ---- async I/O state ----
    const uint Slots = 32;                     // power of two: the low 5 bits of a command id are the slot
    const uint StageBytes = 65536;             // write staging buffer
    const uint WinLines = 8;                   // lines a single read request keeps pinned at once
    const uint RaLines = 4;                    // read-ahead depth
    const uint GStage = Lines, GMisc = Lines + 1, Groups = Lines + 2;
    static Req* req;                           // Slots entries
    static uint* gpend;                        // per group: commands in flight (Guard)
    static uint* gerr;                         // per group: first failing status, 0xFFF = timed out (Guard)
    static uint inflight, depth, cidSeq;       // Guard
    static bool irqMode, dead;
    static ulong prpBase;                      // Slots pages: one PRP list page per slot
    static ulong stage;                        // StageBytes, physically contiguous
    static ulong lastEnd = ~0UL;               // last cache line touched by the previous read (sequential detection)

    public static string ErrText()
    {
        uint e = Err;
        if (e == 1) return "own page tables not active (boot normally, not via Esc)";
        if (e == 2) return "no such NVMe controller";
        if (e == 3) return "BAR0 is an I/O BAR";
        if (e == 4) return "BAR0 not assigned by firmware";
        if (e == 5) return "BAR size looks wrong";
        if (e == 6) return "MapMmio failed";
        if (e == 7) return "registers read as all ones";
        if (e == 8) return "controller has no NVM command set";
        if (e == 9) return "controller needs pages larger than 4 KiB";
        if (e == 10) return "doorbells are outside the BAR";
        if (e == 11) return "controller never stopped (CSTS.RDY stuck at 1)";
        if (e == 12) return "out of pages";
        if (e == 13) return "controller never became ready";
        if (e == 14) return "controller fatal status (CSTS.CFS)";
        if (e == 15) return "queue size limit too small";
        if (e == 16) return "odd LBA size";
        if (e == 17) return "namespace has per-block metadata (unsupported)";
        if (e == 18) return "namespace is empty";
        if (e == 19) return "controller not running";
        if (e == 20) return "command timed out (driver disabled until re-init)";
        if (e == 21) return "command failed (see status)";
        if (e == 22) return "completion id mismatch";
        if (e == 23) return "not initialised (run 'nvme')";
        if (e == 24) return "LBA out of range";
        if (e == 25) return "writes are not armed";
        if (e == 26) return "write outside the armed partition";
        if (e == 27) return "no cache line available (all in flight)";
        if (e == 28) return "controller is owned by a user-space driver (blkd)";
        return "unknown error";
    }

    static bool Fail(uint e) { Err = e; return false; }

    static uint Rd(uint off) => *(uint*)(regs + off);
    static void Wr(uint off, uint v) { *(uint*)(regs + off) = v; }
    static void Barrier() => Cpu.Pause();      // opaque call: no compiler reordering / caching across it
    static ulong PerMs() => Apic.TscKhz != 0 ? Apic.TscKhz : 2000000UL;

    // Polls CSTS until (value & mask) == want. Wait loops call Cpu.Rdtsc so reads are never cached.
    static bool WaitCsts(uint mask, uint want, uint ms)
    {
        ulong s = Cpu.Rdtsc(), lim = PerMs() * ms;
        while ((Rd(0x1C) & mask) != want)
            if (Cpu.Rdtsc() - s > lim) return false;
        return true;
    }

    // ------------------------------------------------------------ helpers

    public static int Digits(uint v)
    {
        int n = 1;
        while (v >= 10) { v /= 10; n++; }
        return n;
    }

    // "123 MiB" / "931 GiB". Returns the number of characters printed (for column padding).
    public static int PrintSize(ulong bytes)
    {
        uint v;
        if (bytes >= (1UL << 30)) { v = (uint)(bytes >> 30); Efi.PrintDec(v); Efi.Print(" GiB"); }
        else { v = (uint)(bytes >> 20); Efi.PrintDec(v); Efi.Print(" MiB"); }
        return Digits(v) + 4;
    }

    // Prints a NUL-terminated ASCII string.
    public static void PrintAscii(byte* s)
    {
        char* b = stackalloc char[272];
        int n = 0;
        while (s[n] != 0 && n < 270) { b[n] = (char)s[n]; n++; }
        b[n] = '\0';
        Efi.PrintRaw(b);
    }

    static void CopyTrim(byte* dst, byte* src, int n)
    {
        for (int i = 0; i < n; i++)
        {
            byte c = src[i];
            dst[i] = (c >= 0x20 && c <= 0x7E) ? c : (byte)' ';
        }
        int len = n;
        while (len > 0 && dst[len - 1] == ' ') len--;
        dst[len] = 0;
    }

    static ulong Page(ulong cur) => cur != 0 ? cur : Pmm.AllocPage();

    // ------------------------------------------------------------ PCI search

    // Counts NVMe controllers (class 01:08:02). If `want` matches the running index, stores its location.
    static uint Walk(uint want, uint* pb, uint* pd, uint* pf)
    {
        uint n = 0;
        RaidSeen = 0;
        for (uint bus = 0; bus < 256; bus++)
            for (uint dev = 0; dev < 32; dev++)
            {
                if ((Pci.Read32(bus, dev, 0, 0) & 0xFFFF) == 0xFFFF) continue;
                uint ht = (Pci.Read32(bus, dev, 0, 0x0C) >> 16) & 0xFF;
                uint nf = (ht & 0x80) != 0 ? 8u : 1u;
                for (uint fn = 0; fn < nf; fn++)
                {
                    if ((Pci.Read32(bus, dev, fn, 0) & 0xFFFF) == 0xFFFF) continue;
                    uint cc = Pci.Read32(bus, dev, fn, 8);
                    if ((cc >> 8) == 0x010802)
                    {
                        if (n == want && pb != null) { *pb = bus; *pd = dev; *pf = fn; }
                        n++;
                    }
                    else if ((cc >> 16) == 0x0104) RaidSeen++;
                }
            }
        return n;
    }

    public static uint Count() => Walk(0xFFFFFFFF, null, null, null);

    // ------------------------------------------------------------ the whitelist

    // The read/write gate. Anything not listed never reaches a ring.
    static bool Allowed(uint qid, uint op)
    {
        if (qid == 0) return op == 0x06 || op == 0x09 || op == 0x05 || op == 0x01;
        if (op == 0x02) return true;                         // Read
        return WriteOk && (op == 0x01 || op == 0x00);        // Write, Flush: only while a partition is armed
    }

    // ------------------------------------------------------------ admin commands (polled, QD1)

    // Builds one 64-byte SQE, rings the SQ doorbell and polls for the completion (2 s timeout).
    // ADMIN QUEUE ONLY, called from Init with nothing else in flight. I/O goes through SubmitIo().
    static bool Cmd(Q* q, uint op, uint nsid, ulong prp1, ulong prp2, uint c10, uint c11, uint c12)
    {
        if (!Allowed(q->Id, op)) Sched.Panic("nvme: opcode not on the whitelist");
        if (!up) { Err = 19; return false; }

        Commands++;
        nextCid = (nextCid + 1) & 0xFFFF;
        uint cid = nextCid;

        uint* e = (uint*)(q->Sq + (ulong)q->Tail * 64);
        for (int i = 0; i < 16; i++) e[i] = 0;
        e[0] = op | (cid << 16);                       // FUSE 0, PSDT 0 (PRP)
        e[1] = nsid;
        e[6] = (uint)prp1; e[7] = (uint)(prp1 >> 32);
        e[8] = (uint)prp2; e[9] = (uint)(prp2 >> 32);
        e[10] = c10; e[11] = c11; e[12] = c12;
        Barrier();

        q->Tail++;
        if (q->Tail == q->Size) q->Tail = 0;
        Wr(0x1000u + 2 * q->Id * stride, q->Tail);     // SQ tail doorbell

        ulong s = Cpu.Rdtsc(), limit = PerMs() * 2000;
        uint* c;
        uint d3;
        while (true)
        {
            c = (uint*)(q->Cq + (ulong)q->Head * 16);
            d3 = c[3];
            if (((d3 >> 16) & 1) == q->Phase) break;   // phase tag flipped: new entry
            if (Cpu.Rdtsc() - s > limit) { up = false; Ready = false; Err = 20; return false; }
        }
        Barrier();
        Result = c[0];

        q->Head++;
        if (q->Head == q->Size) { q->Head = 0; q->Phase ^= 1; }
        Wr(0x1000u + (2 * q->Id + 1) * stride, q->Head);   // CQ head doorbell

        LastStatus = (d3 >> 17) & 0x7FF;               // SCT[10:8] | SC[7:0]
        if (LastStatus != 0) { Err = 21; return false; }
        if ((d3 & 0xFFFF) != cid) { Err = 22; return false; }
        return true;
    }

    // ------------------------------------------------------------ MSI-X

    // Entry 0 (admin CQ) stays masked; entry 1 is the I/O completion vector, delivered to the BSP.
    // Needs the table in BAR0 (the whole BAR is already mapped uncached) and at least 2 vectors.
    static bool SetupMsix()
    {
        if (!Apic.Active || !Sched.Ready) return false;
        uint b = Bus, d = Dev, f = Fn;
        if (((Pci.Read32(b, d, f, 4) >> 16) & 0x10) == 0) return false;     // no capability list

        uint ptr = Pci.Read32(b, d, f, 0x34) & 0xFC;
        uint cap = 0;
        for (int g = 0; g < 48 && ptr >= 0x40; g++)
        {
            uint hdr = Pci.Read32(b, d, f, ptr);
            if ((hdr & 0xFF) == 0x11) { cap = ptr; break; }
            ptr = (hdr >> 8) & 0xFC;
        }
        if (cap == 0) return false;

        uint h0 = Pci.Read32(b, d, f, cap);
        uint ctl = h0 >> 16;
        uint count = (ctl & 0x7FF) + 1;
        uint tb = Pci.Read32(b, d, f, cap + 4);
        uint toff = tb & ~7u;
        if ((tb & 7) != 0 || count < 2) return false;                       // table not in BAR0, or < 2 vectors
        if ((ulong)toff + (ulong)count * 16 > BarSize) return false;

        // enable + function mask while the entries are written
        Pci.Write32(b, d, f, cap, (h0 & 0xFFFF) | ((ctl | 0xC000u) << 16));

        byte* t = regs + toff;
        for (uint i = 0; i < 2; i++)
        {
            uint* e = (uint*)(t + i * 16);
            e[3] = 1;                                                       // masked while we change it
            e[0] = 0xFEE00000u | (Apic.Id << 12);                           // fixed delivery to the BSP
            e[1] = 0;
            e[2] = i == 1 ? (uint)Cpu.VecNvme : 0u;
            e[3] = i == 1 ? 0u : 1u;                                        // entry 1 on, entry 0 stays masked
        }

        Pci.Write32(b, d, f, cap, (h0 & 0xFFFF) | (((ctl | 0x8000u) & ~0x4000u) << 16));   // enable, unmask function
        return true;
    }

    // ------------------------------------------------------------ init

    // Initialises the index-th NVMe controller. Safe to call again (it resets the controller).
    public static bool Init(uint index)
    {
        Mutex* m = Locks.NvmeMutex();
        Mutex.Acquire(m);
        bool r = InitLocked(index);
        Mutex.Release(m);
        return r;
    }

    static bool InitLocked(uint index)
    {
        Ready = false; up = false; Err = 0; WriteOk = false; irqMode = false; dead = false;
        if (Paging.Pml4 == 0) return Fail(1);

        uint b = 0, d = 0, f = 0;
        if (Walk(index, &b, &d, &f) <= index) return Fail(2);
        if (Devices.ClaimedAt(b, d, f)) return Fail(28);
        Index = index; Bus = b; Dev = d; Fn = f;
        PciId = Pci.Read32(b, d, f, 0);

        // ---- size and map BAR0 (same procedure as Xhci.Init): decode off, all 1s, read back, restore ----
        uint cmd = Pci.Read32(b, d, f, 4) & 0xFFFF;          // upper half is status (write-1-to-clear): keep it 0
        uint o0 = Pci.Read32(b, d, f, 0x10);
        if ((o0 & 1) != 0) return Fail(3);
        bool is64 = ((o0 >> 1) & 3) == 2;
        uint o1 = is64 ? Pci.Read32(b, d, f, 0x14) : 0;

        Pci.Write32(b, d, f, 4, cmd & ~7u);
        Pci.Write32(b, d, f, 0x10, 0xFFFFFFFF);
        uint s0 = Pci.Read32(b, d, f, 0x10);
        uint s1 = 0xFFFFFFFF;
        if (is64)
        {
            Pci.Write32(b, d, f, 0x14, 0xFFFFFFFF);
            s1 = Pci.Read32(b, d, f, 0x14);
        }
        Pci.Write32(b, d, f, 0x10, o0);
        if (is64) Pci.Write32(b, d, f, 0x14, o1);

        ulong mask = ((ulong)s1 << 32) | (s0 & 0xFFFFFFF0u);
        BarSize = ~mask + 1;
        Bar = (ulong)(o0 & 0xFFFFFFF0u) | (is64 ? (ulong)o1 << 32 : 0UL);

        // memory decode + bus master on, legacy INTx off (MSI-X or polling)
        Pci.Write32(b, d, f, 4, cmd | 6 | 0x400);

        if (Bar == 0) return Fail(4);
        if (BarSize < 0x2000 || BarSize > 0x4000000) return Fail(5);
        ulong va = Paging.MapMmioAlias(Bar, BarSize);
        if (va == 0) return Fail(6);

        // ---- capabilities ----
        regs = (byte*)va;                                    // alias in PML4 slot 0: valid under every CR3 (the IRQ handler needs that)
        uint capLo = Rd(0), capHi = Rd(4);
        if (capLo == 0xFFFFFFFF && capHi == 0xFFFFFFFF) return Fail(7);

        Mqes = capLo & 0xFFFF;                               // 0-based max queue entries
        Timeout500 = (capLo >> 24) & 0xFF;                   // worst-case enable/disable time, 500 ms units
        Dstrd = capHi & 0xF;
        if (((capHi >> 5) & 1) == 0) return Fail(8);         // CAP.CSS bit 37: NVM command set
        if (((capHi >> 16) & 0xF) != 0) return Fail(9);      // CAP.MPSMIN must allow 4 KiB
        stride = 4u << (int)Dstrd;
        if (0x1000UL + 4UL * stride > BarSize) return Fail(10);
        Version = Rd(8);

        // ---- stop the controller ----
        uint waitMs = (Timeout500 + 1) * 500;
        Wr(0x14, 0);                                         // CC.EN = 0: full controller reset
        if (!WaitCsts(1, 0, waitMs)) return Fail(11);

        pgQ = Page(pgQ); pgAsq = Page(pgAsq); pgAcq = Page(pgAcq); pgIsq = Page(pgIsq);
        pgIcq = Page(pgIcq); pgData = Page(pgData); pgInfo = Page(pgInfo);
        if (pgQ == 0 || pgAsq == 0 || pgAcq == 0 || pgIsq == 0 || pgIcq == 0 || pgData == 0 || pgInfo == 0)
            return Fail(12);
        Pmm.Zero(pgQ, 1); Pmm.Zero(pgAsq, 1); Pmm.Zero(pgAcq, 1); Pmm.Zero(pgIsq, 1);
        Pmm.Zero(pgIcq, 1); Pmm.Zero(pgData, 1); Pmm.Zero(pgInfo, 1);

        if (cacheBase == 0)
        {
            ulong* meta = (ulong*)Heap.AllocZero(Lines * 20);          // tags + stamps (8 B each) + lengths (4 B each)
            ulong c = meta != null ? Pmm.AllocPages(Lines * LineBytes / 4096) : 0;
            if (c != 0)
            {
                ctag = meta; cuse = meta + Lines; clen = (uint*)(meta + 2 * Lines);
                cacheBase = c;
            }
            else if (meta != null) Heap.Free(meta);                    // no cache: the direct path is used
        }
        if (cacheBase != 0) for (uint i = 0; i < Lines; i++) { ctag[i] = 0; clen[i] = 0; cuse[i] = 0; }

        // ---- async state: slot table, per-group counters, PRP list pages, write staging buffer ----
        ulong reqBytes = (ulong)sizeof(Req) * Slots + (ulong)Groups * 8;
        if (req == null)
        {
            req = (Req*)Heap.AllocZero(reqBytes);
            if (req == null) return Fail(12);
            gpend = (uint*)(req + Slots);
            gerr = gpend + Groups;
        }
        else Heap.Fill(req, 0, reqBytes);
        if (prpBase == 0) prpBase = Pmm.AllocPages(Slots);
        if (stage == 0) stage = Pmm.AllocPages(StageBytes / 4096);
        if (prpBase == 0 || stage == 0) return Fail(12);
        inflight = 0; cidSeq = 0; lastEnd = ~0UL;

        if (Mqes < 1) return Fail(15);
        uint asz = 64;
        if (asz > Mqes + 1) asz = Mqes + 1;

        adm = (Q*)pgQ;
        io = (Q*)(pgQ + 64);
        adm->Sq = pgAsq; adm->Cq = pgAcq; adm->Size = asz; adm->Tail = 0; adm->Head = 0; adm->Phase = 1; adm->Id = 0;

        // ---- admin queues, then enable: 64-byte SQEs (IOSQES 6), 16-byte CQEs (IOCQES 4), 4 KiB pages ----
        Wr(0x24, ((asz - 1) << 16) | (asz - 1));             // AQA
        Wr(0x28, (uint)pgAsq); Wr(0x2C, (uint)(pgAsq >> 32));
        Wr(0x30, (uint)pgAcq); Wr(0x34, (uint)(pgAcq >> 32));
        Wr(0x0C, 0xFFFFFFFF);                                // INTMS: mask every pin/MSI vector
        Wr(0x14, 1u | (6u << 16) | (4u << 20));              // EN | IOSQES | IOCQES, CSS 0 (NVM), MPS 0, AMS 0
        if (!WaitCsts(1, 1, waitMs)) return Fail(13);
        if ((Rd(0x1C) & 2) != 0) return Fail(14);            // CSTS.CFS
        up = true;

        // ---- Identify Controller ----
        if (!Cmd(adm, 0x06, 0, pgData, 0, 1, 0, 0)) return false;
        byte* idc = (byte*)pgData;
        Model = (byte*)pgInfo; Serial = (byte*)(pgInfo + 64); Firmware = (byte*)(pgInfo + 96);
        CopyTrim(Model, idc + 24, 40);
        CopyTrim(Serial, idc + 4, 20);
        CopyTrim(Firmware, idc + 64, 8);
        Mdts = idc[77];
        maxCmd = (Mdts == 0 || Mdts >= 5) ? LineBytes : (4096UL << (int)Mdts);   // controller's max transfer, capped at one line
        Nn = *(uint*)(idc + 516);

        // ---- first active namespace (CNS 2), falling back to NSID 1 ----
        Nsid = 1;
        Pmm.Zero(pgData, 1);
        if (Cmd(adm, 0x06, 0, pgData, 0, 2, 0, 0))
        {
            uint first = *(uint*)pgData;
            if (first != 0) Nsid = first;
        }
        Err = 0;

        // ---- Identify Namespace ----
        Pmm.Zero(pgData, 1);
        if (!Cmd(adm, 0x06, Nsid, pgData, 0, 0, 0, 0)) return false;
        byte* ns = (byte*)pgData;
        NsLbas = *(ulong*)ns;                                // NSZE
        uint flbas = ns[26];
        uint fi = (flbas & 0xF) | (((flbas >> 5) & 3) << 4);
        uint lbaf = *(uint*)(ns + 128 + fi * 4);
        uint lbads = (lbaf >> 16) & 0xFF;
        uint ms = lbaf & 0xFFFF;
        if (NsLbas == 0) return Fail(18);
        if (lbads < 9 || lbads > 12) return Fail(16);
        if (ms != 0) return Fail(17);
        LbaSize = 1u << (int)lbads;

        // ---- I/O queue pair (QID 1) ----
        if (!Cmd(adm, 0x09, 0, 0, 0, 0x07, 0, 0)) return false;       // Set Features: Number of Queues (1 + 1)
        uint isz = 64;
        if (isz > Mqes + 1) isz = Mqes + 1;
        depth = Slots;
        if (depth > isz - 1) depth = isz - 1;                         // the SQ can never be full
        io->Sq = pgIsq; io->Cq = pgIcq; io->Size = isz; io->Tail = 0; io->Head = 0; io->Phase = 1; io->Id = 1;

        irqMode = SetupMsix();                                        // false = waiters poll the CQ
        uint cqFlags = irqMode ? ((1u << 16) | 2u | 1u) : 1u;         // IV 1, IEN, PC  /  PC only

        if (!Cmd(adm, 0x05, 0, pgIcq, 0, ((isz - 1) << 16) | 1, cqFlags, 0)) return false;          // Create IO CQ
        if (!Cmd(adm, 0x01, 0, pgIsq, 0, ((isz - 1) << 16) | 1, (1u << 16) | 1, 0)) return false;   // Create IO SQ -> CQ 1

        Ready = true;
        return true;
    }

    // ------------------------------------------------------------ async core

    // Guard held. Retires every finished command on the I/O CQ and wakes the sleepers. Returns how many.
    static uint DrainLocked()
    {
        if (io == null || io->Size == 0 || req == null) return 0;
        Barrier();
        uint n = 0;
        while (true)
        {
            uint d3 = *(uint*)(io->Cq + (ulong)io->Head * 16 + 12);
            if (((d3 >> 16) & 1) != io->Phase) break;

            uint cid = d3 & 0xFFFF;
            uint status = (d3 >> 17) & 0x7FF;
            Req* r = req + (cid & (Slots - 1));
            if (r->State == 1 && r->Cid == cid)
            {
                r->State = 0;
                r->Status = status;
                uint g = r->Group;
                if (status != 0 && gerr[g] == 0) gerr[g] = status;
                if (gpend[g] != 0) gpend[g]--;
                if (inflight != 0) inflight--;
            }
            else Strays++;

            io->Head++;
            if (io->Head == io->Size) { io->Head = 0; io->Phase ^= 1; }
            n++;
        }
        if (n != 0)
        {
            Wr(0x1000u + (2 * io->Id + 1) * stride, io->Head);          // CQ head doorbell
            if (Sched.Ready) Sched.WakeAllLocked(Locks.NvmeQueue());
        }
        return n;
    }

    // Guard held. A command older than 2 s: give up on everything in flight, like the old polled timeout did.
    static void CheckTimeoutLocked()
    {
        if (inflight == 0) return;
        bool late = false;
        ulong nowT = Cpu.Ticks;
        for (uint i = 0; i < Slots; i++)
            if (req[i].State == 1 && nowT > req[i].Tick && nowT - req[i].Tick > 200) { late = true; break; }
        if (!late) return;

        for (uint i = 0; i < Slots; i++)
        {
            if (req[i].State != 1) continue;
            req[i].State = 2;                          // abandoned: never reused until the next Init
            uint g = req[i].Group;
            gerr[g] = 0xFFF;
            if (gpend[g] != 0) gpend[g]--;
        }
        inflight = 0;
        dead = true; up = false; Ready = false; Err = 20;
        if (Sched.Ready) Sched.WakeAllLocked(Locks.NvmeQueue());
    }

    // Vector Cpu.VecNvme, interrupt context (called by Cpu.Dispatch before the EOI).
    public static void OnIrq()
    {
        if (!irqMode || io == null) return;
        WaitQueue* q = Locks.NvmeQueue();
        ulong f = Lock.Acquire(&q->Guard);
        Irqs++;
        DrainLocked();
        Lock.Release(&q->Guard, f);
    }

    // Keyboard.InputThread, every tick. Catches a lost interrupt and enforces the command timeout.
    public static void Tick()
    {
        if (!Ready || io == null || inflight == 0) return;
        WaitQueue* q = Locks.NvmeQueue();
        ulong f = Lock.Acquire(&q->Guard);
        DrainLocked();
        CheckTimeoutLocked();
        Lock.Release(&q->Guard, f);
    }

    // No MSI-X: collect finished commands now (cheap when nothing is in flight).
    static void PollNow()
    {
        if (irqMode || inflight == 0) return;
        WaitQueue* q = Locks.NvmeQueue();
        ulong f = Lock.Acquire(&q->Guard);
        DrainLocked();
        Lock.Release(&q->Guard, f);
    }

    // Guard held with flags f. Waits for "something happened" and returns with the Guard held again
    // (new flags). MSI-X: sleep on the queue, the interrupt wakes us. Otherwise: yield and poll.
    static ulong Block(WaitQueue* q, ulong f)
    {
        if (irqMode && Sched.Ready && (f & 0x200) != 0)
        {
            Sched.Wait(q, f);                          // releases the Guard
            return Lock.Acquire(&q->Guard);
        }
        Lock.Release(&q->Guard, f);
        if (Sched.Ready) Sched.Yield(); else Cpu.Pause();
        ulong nf = Lock.Acquire(&q->Guard);
        DrainLocked();
        CheckTimeoutLocked();
        return nf;
    }

    // Starts a new round for group g. Precondition: nothing of g is in flight.
    static void GroupReset(uint g)
    {
        WaitQueue* q = Locks.NvmeQueue();
        ulong f = Lock.Acquire(&q->Guard);
        gerr[g] = 0;
        Lock.Release(&q->Guard, f);
    }

    // Sleeps until every command of group g has finished. False if one failed or timed out (Err set).
    static bool WaitGroup(uint g)
    {
        WaitQueue* q = Locks.NvmeQueue();
        ulong f = Lock.Acquire(&q->Guard);
        while (gpend[g] != 0) f = Block(q, f);
        uint e = gerr[g];
        Lock.Release(&q->Guard, f);
        if (e != 0) { LastStatus = e; Err = e == 0xFFF ? 20u : 21u; return false; }
        return true;
    }

    // Sleeps until at least one command has finished. False if nothing is in flight (nothing would wake us).
    static bool WaitProgress()
    {
        WaitQueue* q = Locks.NvmeQueue();
        ulong f = Lock.Acquire(&q->Guard);
        uint before = inflight;
        bool ok = before != 0;
        while (ok && inflight >= before && !dead) f = Block(q, f);
        Lock.Release(&q->Guard, f);
        return ok;
    }

    // Queues ONE command of group g and returns without waiting for it. Sleeps only if every slot is busy.
    // buf = page-aligned memory (identity-mapped), bytes = transfer size (<= 64 KiB, 0 for Flush).
    // NvmeMutex held by the caller: it owns the buffer for as long as g has commands in flight.
    static bool SubmitIo(uint g, uint op, ulong lba, uint count, ulong buf, ulong bytes)
    {
        if (!Allowed(1, op)) Sched.Panic("nvme: opcode not on the whitelist");
        if (bytes > 65536) Sched.Panic("nvme: transfer larger than 64 KiB");

        WaitQueue* q = Locks.NvmeQueue();
        ulong f = Lock.Acquire(&q->Guard);
        uint s = Slots;
        while (true)
        {
            if (dead || !up) { Err = dead ? 20u : 19u; Lock.Release(&q->Guard, f); return false; }
            if (inflight < depth)
            {
                s = 0;
                while (s < Slots && req[s].State != 0) s++;
                if (s < Slots) break;
            }
            f = Block(q, f);                           // all slots busy: wait for a completion
        }

        cidSeq++;
        uint cid = ((cidSeq & 0x7FF) << 5) | s;
        Req* r = req + s;
        r->State = 1; r->Cid = cid; r->Group = g; r->Status = 0; r->Tick = Cpu.Ticks;
        gpend[g]++;
        inflight++;
        if (inflight > PeakInflight) PeakInflight = inflight;
        Commands++;
        if (op == 0x02) { Reads++; BytesRead += bytes; }
        else if (op == 0x01) { Writes++; BytesWritten += bytes; }

        ulong prp2 = 0;
        if (bytes != 0)
        {
            ulong pages = (bytes + 4095) / 4096;
            if (pages == 2) prp2 = buf + 4096;
            else if (pages > 2)
            {
                ulong list = prpBase + (ulong)s * 4096;                 // this slot's own PRP list page
                ulong* l = (ulong*)list;
                for (ulong i = 1; i < pages; i++) l[i - 1] = buf + i * 4096;
                prp2 = list;
            }
        }

        uint* e = (uint*)(io->Sq + (ulong)io->Tail * 64);
        for (int i = 0; i < 16; i++) e[i] = 0;
        e[0] = op | (cid << 16);
        e[1] = Nsid;
        e[6] = (uint)buf; e[7] = (uint)(buf >> 32);
        e[8] = (uint)prp2; e[9] = (uint)(prp2 >> 32);
        e[10] = (uint)lba; e[11] = (uint)(lba >> 32);
        e[12] = count == 0 ? 0u : count - 1;
        Barrier();

        io->Tail++;
        if (io->Tail == io->Size) io->Tail = 0;
        Wr(0x1000u + 2 * io->Id * stride, io->Tail);                    // SQ tail doorbell
        Lock.Release(&q->Guard, f);
        return true;
    }

    // One command, waited for (misc group: bounce-page reads, flush).
    static bool IoSync(uint op, ulong lba, uint count, ulong buf, ulong bytes)
    {
        GroupReset(GMisc);
        if (!SubmitIo(GMisc, op, lba, count, buf, bytes)) return false;
        return WaitGroup(GMisc);
    }

    // ------------------------------------------------------------ cache

    static int FindLine(ulong li)
    {
        for (uint i = 0; i < Lines; i++)
            if (ctag[i] == li + 1) return (int)i;
        return -1;
    }

    // A line that may be reused right now: nothing in flight on it and not touched by the current
    // request (cuse <= pin). -1 if there is none. NvmeMutex held.
    static int Victim(ulong pin)
    {
        PollNow();
        Barrier();
        int v = -1;
        ulong best = ~0UL;
        for (uint i = 0; i < Lines; i++)
        {
            if (gpend[i] != 0) continue;                // the controller may still be writing into it
            if (ctag[i] == 0) return (int)i;
            if (cuse[i] > pin) continue;                // belongs to the request in progress
            if (cuse[i] < best) { best = cuse[i]; v = (int)i; }
        }
        return v;
    }

    // Like Victim, but sleeps until one is free.
    static int GetVictim(ulong pin)
    {
        while (true)
        {
            int v = Victim(pin);
            if (v >= 0) return v;
            if (!WaitProgress()) { Err = 27; return -1; }
        }
    }

    // Claims line slot v for line li and queues the reads for it (one or more commands). Does NOT wait.
    // On failure the line is left empty; commands already queued keep the slot reserved until they land.
    static bool StartLine(int v, ulong li)
    {
        ulong start = li * LineBytes;
        ulong total = NsLbas * LbaSize;
        ulong len = total - start;                      // caller guarantees start < total
        if (len > LineBytes) len = LineBytes;

        ctag[v] = li + 1; clen[v] = (uint)len; cuse[v] = ++useTick;
        GroupReset((uint)v);

        ulong dst = cacheBase + (ulong)v * LineBytes;
        ulong done = 0;
        while (done < len)                              // one command, or several if MDTS is small
        {
            ulong n = len - done;
            if (n > maxCmd) n = maxCmd;
            if (!SubmitIo((uint)v, 0x02, (start + done) / LbaSize, (uint)(n / LbaSize), dst + done, n))
            {
                ctag[v] = 0; clen[v] = 0;
                return false;
            }
            done += n;
        }
        return true;
    }

    // Drops every line that overlaps [off, off+len). NvmeMutex held. A line with reads still in flight stays
    // reserved (Victim skips it) but is no longer found, so stale data is never served.
    static void InvalidateRange(ulong off, ulong len)
    {
        if (cacheBase == 0 || len == 0) return;
        ulong a = off / LineBytes, b = (off + len - 1) / LineBytes;
        for (uint i = 0; i < Lines; i++)
        {
            if (ctag[i] == 0) continue;
            ulong t = ctag[i] - 1;
            if (t >= a && t <= b) { ctag[i] = 0; clen[i] = 0; }
        }
    }

    // ------------------------------------------------------------ reads

    // Reads `count` blocks (count * LbaSize <= 4096) into the bounce page, synchronously.
    static bool ReadBlocks(ulong lba, uint count)
    {
        if (!Ready) { Err = 23; return false; }
        if (count == 0 || count > 4096 / LbaSize || lba >= NsLbas || lba + count > NsLbas) { Err = 24; return false; }
        return IoSync(0x02, lba, count, pgData, (ulong)count * LbaSize);
    }

    // Reads any byte range of the namespace (offsets are from the start of the disk).
    public static bool ReadBytes(ulong off, ulong len, byte* dst)
    {
        Mutex* m = Locks.NvmeMutex();
        Mutex.Acquire(m);
        bool ok = ReadBytesLocked(off, len, dst);
        Mutex.Release(m);
        return ok;
    }

    // The read pipeline, per window of up to WinLines lines:
    //   A. restamp the lines that are already cached (so they cannot be chosen as victims)
    //   B. claim a victim for every missing line and queue its read: all of them are in flight together
    //   R. read-ahead: queue the next RaLines lines too (only for sequential access or multi-line requests)
    //   C. wait for each window line in order and copy it out while the others are still arriving
    static bool ReadBytesLocked(ulong off, ulong len, byte* dst)
    {
        if (!Ready) { Err = 23; return false; }
        if (cacheBase == 0) return ReadBytesDirect(off, len, dst);

        ulong total = NsLbas * LbaSize;
        if (off >= total || len > total - off) { Err = 24; return false; }
        if (len == 0) return true;

        ulong maxLine = (total - 1) / LineBytes;
        ulong firstLine = off / LineBytes;
        ulong lastLine = (off + len - 1) / LineBytes;
        bool ra = firstLine == lastEnd || firstLine == lastEnd + 1 || lastLine > firstLine;

        while (len > 0)
        {
            ulong li0 = off / LineBytes;
            ulong liLast = (off + len - 1) / LineBytes;
            ulong liEnd = li0 + WinLines - 1;
            if (liEnd > liLast) liEnd = liLast;
            ulong pin = useTick;                        // lines stamped after this belong to this window

            for (ulong li = li0; li <= liEnd; li++)     // A
            {
                int s = FindLine(li);
                if (s >= 0) { CacheHits++; cuse[s] = ++useTick; }
            }

            for (ulong li = li0; li <= liEnd; li++)     // B
            {
                if (FindLine(li) >= 0) continue;
                CacheMisses++;
                int v = GetVictim(pin);
                if (v < 0) return false;
                if (!StartLine(v, li)) return false;
            }

            if (ra)                                     // R
            {
                ulong raEnd = liEnd + RaLines;
                if (raEnd > maxLine) raEnd = maxLine;
                for (ulong li = liEnd + 1; li <= raEnd; li++)
                {
                    if (FindLine(li) >= 0) continue;
                    int v = Victim(pin);                // never sleeps for read-ahead
                    if (v < 0) break;
                    if (!StartLine(v, li)) break;
                }
            }

            for (ulong li = li0; li <= liEnd; li++)     // C
            {
                int s = FindLine(li);
                if (s < 0) { Err = 27; return false; }  // cannot happen: window lines are pinned
                if (!WaitGroup((uint)s)) { ctag[s] = 0; clen[s] = 0; return false; }

                ulong inOff = off % LineBytes;
                ulong avail = clen[s] - inOff;          // clen > inOff because off < total
                ulong take = len < avail ? len : avail;
                Heap.Copy(dst, (byte*)(cacheBase + (ulong)s * LineBytes + inOff), take);
                dst += take; off += take; len -= take;
            }
        }
        lastEnd = lastLine;
        return true;
    }

    // Used only if the cache could not be allocated: one bounce-page command at a time.
    static bool ReadBytesDirect(ulong off, ulong len, byte* dst)
    {
        ulong bs = LbaSize;
        ulong perCmd = 4096 / bs;
        byte* data = (byte*)pgData;
        while (len > 0)
        {
            ulong lba = off / bs;
            ulong inOff = off % bs;
            ulong need = (inOff + len + bs - 1) / bs;
            uint cnt = need > perCmd ? (uint)perCmd : (uint)need;
            if (!ReadBlocks(lba, cnt)) return false;
            ulong avail = (ulong)cnt * bs - inOff;
            ulong take = len < avail ? len : avail;
            Heap.Copy(dst, data + inOff, take);
            dst += take; off += take; len -= take;
        }
        return true;
    }

    // ------------------------------------------------------------ writes

    public static bool WriteOk;                        // guarded by NvmeMutex
    public static ulong WriteLo, WriteHi;              // LBA range [Lo, Hi) that writes may touch
    public static ulong Writes, BytesWritten;

    // Thread context. Arms writes for LBAs [lo, hi).
    public static void EnableWrites(ulong lo, ulong hi)
    {
        Mutex* m = Locks.NvmeMutex();
        Mutex.Acquire(m);
        WriteLo = lo; WriteHi = hi; WriteOk = true;
        Mutex.Release(m);
    }

    public static void DisableWrites()
    {
        Mutex* m = Locks.NvmeMutex();
        Mutex.Acquire(m);
        WriteOk = false; WriteLo = 0; WriteHi = 0;
        Mutex.Release(m);
    }

    // Writes `span` bytes from the stage buffer to lba: one command per maxCmd bytes, all in flight together.
    // Always waits for all of them before returning, because the stage buffer is reused by the next call.
    static bool WriteStage(ulong lba, ulong span)
    {
        GroupReset(GStage);
        ulong done = 0;
        bool ok = true;
        while (done < span)
        {
            ulong n = span - done;
            if (n > maxCmd) n = maxCmd;
            if (!SubmitIo(GStage, 0x01, lba + done / LbaSize, (uint)(n / LbaSize), stage + done, n)) { ok = false; break; }
            done += n;
        }
        bool w = WaitGroup(GStage);
        return ok && w;
    }

    // Writes any byte range (offsets from the start of the disk), up to 64 KiB per round.
    // Partial first / last blocks are read-modify-write (through the bounce page), the rest goes straight
    // from the stage buffer.
    public static bool WriteBytes(ulong off, ulong len, byte* src)
    {
        Mutex* m = Locks.NvmeMutex();
        Mutex.Acquire(m);
        bool ok = WriteBytesLocked(off, len, src);
        InvalidateRange(off, len);                     // even on failure: a partial write may have landed
        Mutex.Release(m);
        return ok;
    }

    static bool WriteBytesLocked(ulong off, ulong len, byte* src)
    {
        if (!Ready) { Err = 23; return false; }
        if (!WriteOk) { Err = 25; return false; }
        ulong bs = LbaSize;
        byte* stg = (byte*)stage;

        while (len > 0)
        {
            ulong lba = off / bs;
            ulong inOff = off % bs;
            ulong take = StageBytes - inOff;
            if (take > len) take = len;
            ulong span = (inOff + take + bs - 1) / bs * bs;          // bytes covered by whole blocks, <= StageBytes
            uint count = (uint)(span / bs);

            if (lba >= NsLbas || lba + count > NsLbas) { Err = 24; return false; }
            if (lba < WriteLo || lba + count > WriteHi) { Err = 26; return false; }

            if (inOff != 0)                                          // keep the bytes before us in the first block
            {
                if (!ReadBlocks(lba, 1)) return false;
                Heap.Copy(stg, (byte*)pgData, bs);
            }
            if (((inOff + take) % bs) != 0 && !(count == 1 && inOff != 0))   // ...and after us in the last block
            {
                if (!ReadBlocks(lba + count - 1, 1)) return false;
                Heap.Copy(stg + span - bs, (byte*)pgData, bs);
            }

            Heap.Copy(stg + inOff, src, take);
            if (!WriteStage(lba, span)) return false;
            src += take; off += take; len -= take;
        }
        return true;
    }

    // NVM Flush: everything written so far is on stable media when this returns true.
    public static bool Flush()
    {
        Mutex* m = Locks.NvmeMutex();
        Mutex.Acquire(m);
        bool ok;
        if (!Ready) { Err = 23; ok = false; }
        else if (!WriteOk) { Err = 25; ok = false; }
        else ok = IoSync(0x00, 0, 0, 0, 0);
        Mutex.Release(m);
        return ok;
    }

    // ------------------------------------------------------------ dump (shell: nvme)

    public static void Dump()
    {
        Efi.Print("  model      : "); PrintAscii(Model); Efi.Print("\n");
        Efi.Print("  serial     : "); PrintAscii(Serial);
        Efi.Print("  firmware "); PrintAscii(Firmware); Efi.Print("\n");
        Efi.Print("  pci        : "); Pci.HexN(Bus, 2); Efi.Print(":"); Pci.HexN(Dev, 2); Efi.Print("."); Pci.HexN(Fn, 1);
        Efi.Print("  "); Pci.HexN(PciId & 0xFFFF, 4); Efi.Print(":"); Pci.HexN(PciId >> 16, 4); Efi.Print("\n");
        Efi.Print("  nvme ver   : "); Efi.PrintDec(Version >> 16); Efi.Print("."); Efi.PrintDec((Version >> 8) & 0xFF);
        Efi.Print("  bar0 "); Efi.PrintHex(Bar); Efi.Print(" size "); Efi.PrintHex(BarSize); Efi.Print("\n");
        Efi.Print("  queues     : up to "); Efi.PrintDec(Mqes + 1); Efi.Print(" entries, doorbell stride ");
        Efi.PrintDec(stride); Efi.Print(" B, timeout "); Efi.PrintDec((Timeout500 + 1) * 500); Efi.Print(" ms\n");
        Efi.Print("  max xfer   : ");
        if (Mdts == 0) Efi.Print("no limit"); else { Efi.PrintDec(4u << (int)Mdts); Efi.Print(" KiB"); }
        Efi.Print("   (we use up to "); Efi.PrintDec((uint)(maxCmd / 1024)); Efi.Print(" KiB per command)\n");
        Efi.Print("  namespace  : #"); Efi.PrintDec(Nsid); Efi.Print(" of "); Efi.PrintDec(Nn); Efi.Print(", ");
        PrintSize(NsLbas * LbaSize); Efi.Print(", "); Efi.PrintDec(LbaSize); Efi.Print(" B blocks, ");
        Efi.PrintHex(NsLbas); Efi.Print(" blocks\n");
        Efi.Print("  async io   : depth "); Efi.PrintDec(depth); Efi.Print(", peak in flight "); Efi.PrintDec((uint)PeakInflight);
        Efi.Print(", completion ");
        if (irqMode) { Efi.Print("MSI-X vector "); Efi.PrintDec(Cpu.VecNvme); Efi.Print(" ("); Efi.PrintDec((uint)Irqs); Efi.Print(" irqs)"); }
        else Efi.Print("polled (no usable MSI-X)");
        Efi.Print(", stray "); Efi.PrintDec((uint)Strays); Efi.Print("\n");
        Efi.Print("  cache      : "); Efi.PrintDec((uint)CacheHits); Efi.Print(" hits, ");
        Efi.PrintDec((uint)CacheMisses); Efi.Print(" misses ("); Efi.PrintDec(Lines * LineBytes / 1024); Efi.Print(" KiB, read-ahead ");
        Efi.PrintDec(RaLines); Efi.Print(" lines)\n");
        Efi.Print("  commands   : "); Efi.PrintDec((uint)Commands); Efi.Print("  reads "); Efi.PrintDec((uint)Reads);
        Efi.Print("  writes "); Efi.PrintDec((uint)Writes);
        Efi.Print("  (whitelist active)\n");
    }
}
#endif
