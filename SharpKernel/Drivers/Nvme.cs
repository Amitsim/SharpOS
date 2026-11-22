// Nvme.cs - step 8 + Phase 9a: NVMe driver (READ ONLY unless armed).
//
// Polled: one admin queue pair, one I/O queue pair, one command in flight, one 4 KiB bounce
// page for data. Pin/MSI interrupts are masked (INTMS), nothing is ever delivered to the CPU.
//
// Nothing here can modify the disk. Cmd() is the only way a command reaches a ring and it
// panics on any opcode outside a tiny whitelist:
//     admin queue : Identify (06), Set Features (09), Create IO CQ (05), Create IO SQ (01)
//     I/O queue   : Read (02)
// No Write, Write Zeroes, Write Uncorrectable, Dataset Management (TRIM), Flush, Format NVM,
// Sanitize, Firmware Commit, Delete queue. To add one, you must edit Allowed() on purpose.
//
// Needs Paging.Init() (so after ExitBootServices) and Locks.Init(). Init() resets the
// controller (CC.EN = 0 then 1): that clears queue state, it does not touch stored data.
// Thread context only (Pmm/Heap/Paging are used, the mutex may sleep). R4/R5 in the rules.

static unsafe class Nvme
{
    public static bool Ready;                  // admin + I/O queues exist, reads work
    public static uint Err, LastStatus;        // LastStatus = SCT << 8 | SC of the last failed command
    public static uint Index;                  // which controller (n-th, class 01:08:02) is initialised
    public static uint Bus, Dev, Fn, PciId;
    public static ulong Bar, BarSize;
    public static uint Version, Mqes, Dstrd, Timeout500, Mdts, Nn;
    public static uint Nsid, LbaSize;
    public static ulong NsLbas;
    public static ulong Commands, Reads, BytesRead;
    public static uint RaidSeen;               // 01:04 controllers seen by the last PCI walk (BIOS hint)
    public static uint Result;                 // DW0 of the last completion
    public static byte* Model, Serial, Firmware;

    struct Q { public ulong Sq, Cq; public uint Size, Tail, Head, Phase, Id; }

    static byte* regs;
    static uint stride;                        // doorbell stride in bytes
    static bool up;                            // controller enabled and not timed out
    static ulong pgQ, pgAsq, pgAcq, pgIsq, pgIcq, pgData, pgInfo;
    static Q* adm;
    static Q* io;
    static uint nextCid;
    const uint LineBytes = 65536, Lines = 16;
    static ulong cacheBase;                    // Lines * LineBytes, physically contiguous (identity-mapped)
    static ulong pgPrp;                        // PRP list page for multi-page commands
    static ulong* ctag;                        // line index + 1, 0 = empty
    static ulong* cuse;                        // LRU stamp
    static uint* clen;                         // valid bytes in the line (last line of the disk can be short)
    static ulong useTick, maxCmd;
    public static ulong CacheHits, CacheMisses;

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
        return "unknown error";
    }

    static bool Fail(uint e) { Err = e; return false; }

    static uint Rd(uint off) => *(uint*)(regs + off);
    static void Wr(uint off, uint v) { *(uint*)(regs + off) = v; }
    static void Barrier() => Cpu.Pause();      // opaque call: no compiler reordering of ring stores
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

    // ------------------------------------------------------------ command submission

    // The read/write gate. Anything not listed never reaches a ring.
    static bool Allowed(uint qid, uint op)
    {
        if (qid == 0) return op == 0x06 || op == 0x09 || op == 0x05 || op == 0x01;
        if (op == 0x02) return true;                         // Read
        return WriteOk && (op == 0x01 || op == 0x00);        // Write, Flush: only while a partition is armed
    }

    // Builds one 64-byte SQE, rings the SQ doorbell and polls for the completion (2 s timeout).
    static bool Cmd(Q* q, uint op, uint nsid, ulong prp1, ulong prp2, uint c10, uint c11, uint c12)
    {
        if (!Allowed(q->Id, op)) Sched.Panic("nvme: opcode not on the read-only whitelist");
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
        Ready = false; up = false; Err = 0; WriteOk = false;
        if (Paging.Pml4 == 0) return Fail(1);

        uint b = 0, d = 0, f = 0;
        if (Walk(index, &b, &d, &f) <= index) return Fail(2);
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

        // memory decode + bus master on, legacy INTx off (we poll)
        Pci.Write32(b, d, f, 4, cmd | 6 | 0x400);

        if (Bar == 0) return Fail(4);
        if (BarSize < 0x2000 || BarSize > 0x4000000) return Fail(5);
        ulong va = Paging.MapMmioAlias(Bar, BarSize);
        if (va == 0) return Fail(6);

        // ---- capabilities ----
        regs = (byte*)va;                                    // alias in PML4 slot 0: valid under every CR3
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
        pgIcq = Page(pgIcq); pgData = Page(pgData); pgInfo = Page(pgInfo); pgPrp = Page(pgPrp);
        if (pgQ == 0 || pgAsq == 0 || pgAcq == 0 || pgIsq == 0 || pgIcq == 0 || pgData == 0 || pgInfo == 0 || pgPrp == 0)
            return Fail(12);
        Pmm.Zero(pgQ, 1); Pmm.Zero(pgAsq, 1); Pmm.Zero(pgAcq, 1); Pmm.Zero(pgIsq, 1);
        Pmm.Zero(pgIcq, 1); Pmm.Zero(pgData, 1); Pmm.Zero(pgInfo, 1); Pmm.Zero(pgPrp, 1);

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
        io->Sq = pgIsq; io->Cq = pgIcq; io->Size = isz; io->Tail = 0; io->Head = 0; io->Phase = 1; io->Id = 1;

        if (!Cmd(adm, 0x05, 0, pgIcq, 0, ((isz - 1) << 16) | 1, 1, 0)) return false;               // Create IO CQ: contiguous, no IRQ
        if (!Cmd(adm, 0x01, 0, pgIsq, 0, ((isz - 1) << 16) | 1, (1u << 16) | 1, 0)) return false;  // Create IO SQ -> CQ 1

        Ready = true;
        return true;
    }

    // ------------------------------------------------------------ reads

    // Reads `count` blocks into physically contiguous, page-aligned memory at dst (identity-mapped).
    // count * LbaSize <= 64 KiB. NvmeMutex held.
    static bool ReadRun(ulong lba, uint count, ulong dst)
    {
        if (!Ready) { Err = 23; return false; }
        if (count == 0 || lba >= NsLbas || lba + count > NsLbas) { Err = 24; return false; }

        ulong bytes = (ulong)count * LbaSize;
        ulong pages = (bytes + 4095) / 4096;
        ulong prp2 = 0;
        if (pages == 2) prp2 = dst + 4096;
        else if (pages > 2)
        {
            ulong* l = (ulong*)pgPrp;                                   // entries for pages 1..n-1
            for (ulong i = 1; i < pages; i++) l[i - 1] = dst + i * 4096;
            prp2 = pgPrp;
        }
        Reads++;
        BytesRead += bytes;
        return Cmd(io, 0x02, Nsid, dst, prp2, (uint)lba, (uint)(lba >> 32), count - 1);
    }

    static int FindLine(ulong li)
    {
        for (uint i = 0; i < Lines; i++)
            if (ctag[i] == li + 1) return (int)i;
        return -1;
    }

    // Loads line li into a free or least-recently-used slot. Returns the slot, or -1 (Err set).
    static int FillLine(ulong li)
    {
        uint v = 0;
        ulong best = ~0UL;
        for (uint i = 0; i < Lines; i++)
        {
            if (ctag[i] == 0) { v = i; break; }
            if (cuse[i] < best) { best = cuse[i]; v = i; }
        }
        ctag[v] = 0; clen[v] = 0;                                       // stays empty if a read fails below

        ulong start = li * LineBytes;
        ulong total = NsLbas * LbaSize;
        if (start >= total) { Err = 24; return -1; }
        ulong len = total - start;
        if (len > LineBytes) len = LineBytes;

        ulong dst = cacheBase + (ulong)v * LineBytes;
        ulong done = 0;
        while (done < len)                                              // one command, or several if MDTS is small
        {
            ulong n = len - done;
            if (n > maxCmd) n = maxCmd;
            if (!ReadRun((start + done) / LbaSize, (uint)(n / LbaSize), dst + done)) return -1;
            done += n;
        }
        ctag[v] = li + 1;
        clen[v] = (uint)len;
        return (int)v;
    }

    // Drops every line that overlaps [off, off+len). NvmeMutex held.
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
    // Reads `count` blocks (count * LbaSize <= 4096) into the bounce page.
    static bool ReadBlocks(ulong lba, uint count)
    {
        if (!Ready) { Err = 23; return false; }
        if (count == 0 || count > 4096 / LbaSize || lba >= NsLbas || lba + count > NsLbas) { Err = 24; return false; }
        Reads++;
        BytesRead += (ulong)count * LbaSize;
        return Cmd(io, 0x02, Nsid, pgData, 0, (uint)lba, (uint)(lba >> 32), count - 1);   // PRP1 = bounce page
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

    static bool ReadBytesLocked(ulong off, ulong len, byte* dst)
    {
        if (!Ready) { Err = 23; return false; }
        if (cacheBase == 0) return ReadBytesDirect(off, len, dst);

        ulong total = NsLbas * LbaSize;
        if (off >= total || len > total - off) { Err = 24; return false; }

        while (len > 0)
        {
            ulong li = off / LineBytes;
            int s = FindLine(li);
            if (s < 0) { CacheMisses++; s = FillLine(li); if (s < 0) return false; }
            else CacheHits++;
            cuse[s] = ++useTick;

            ulong inOff = off % LineBytes;
            ulong avail = clen[s] - inOff;                              // clen > inOff because off < total
            ulong take = len < avail ? len : avail;
            Heap.Copy(dst, (byte*)(cacheBase + (ulong)s * LineBytes + inOff), take);
            dst += take; off += take; len -= take;
        }
        return true;
    }

    // The old 4 KiB-per-command path, used only if the cache could not be allocated.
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
    // ------------------------------------------------------------ writes (Phase 9a)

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

    // Writes `count` blocks from the bounce page (already filled) to lba. Mutex held.
    static bool WriteBlocks(ulong lba, uint count)
    {
        if (!Ready) { Err = 23; return false; }
        if (!WriteOk) { Err = 25; return false; }
        if (count == 0 || count > 4096 / LbaSize || lba >= NsLbas || lba + count > NsLbas) { Err = 24; return false; }
        if (lba < WriteLo || lba + count > WriteHi) { Err = 26; return false; }
        Writes++;
        BytesWritten += (ulong)count * LbaSize;
        return Cmd(io, 0x01, Nsid, pgData, 0, (uint)lba, (uint)(lba >> 32), count - 1);   // NVM Write, PRP1 = bounce page
    }

    // Writes any byte range (offsets from the start of the disk). Partial blocks are read-modify-write.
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
        ulong perCmd = 4096 / bs;
        byte* data = (byte*)pgData;
        while (len > 0)
        {
            ulong lba = off / bs;
            ulong inOff = off % bs;
            ulong need = (inOff + len + bs - 1) / bs;
            uint cnt = need > perCmd ? (uint)perCmd : (uint)need;
            ulong avail = (ulong)cnt * bs - inOff;
            ulong take = len < avail ? len : avail;
            bool whole = inOff == 0 && take == (ulong)cnt * bs;
            if (!whole && !ReadBlocks(lba, cnt)) return false;        // keep the bytes we are not changing
            Heap.Copy(data + inOff, src, take);
            if (!WriteBlocks(lba, cnt)) return false;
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
        else ok = Cmd(io, 0x00, Nsid, 0, 0, 0, 0, 0);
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
        Efi.Print("   (we use 4 KiB per command)\n");
        Efi.Print("  namespace  : #"); Efi.PrintDec(Nsid); Efi.Print(" of "); Efi.PrintDec(Nn); Efi.Print(", ");
        PrintSize(NsLbas * LbaSize); Efi.Print(", "); Efi.PrintDec(LbaSize); Efi.Print(" B blocks, ");
        Efi.PrintHex(NsLbas); Efi.Print(" blocks\n");
        Efi.Print("  cache      : "); Efi.PrintDec((uint)CacheHits); Efi.Print(" hits, ");
        Efi.PrintDec((uint)CacheMisses); Efi.Print(" misses ("); Efi.PrintDec(Lines * LineBytes / 1024); Efi.Print(" KiB)\n");
        Efi.Print("  commands   : "); Efi.PrintDec((uint)Commands); Efi.Print("  reads "); Efi.PrintDec((uint)Reads);
        Efi.Print("  (read-only whitelist active)\n");
    }
}
