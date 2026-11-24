using System;

namespace UserSpace.DevProbe;

// Phase 1 acceptance program. init claims a PCI device ("devprobe <index>") and spawns this with the Dev
// handle MOVED into slot 0. We ask for memory decode, map the first usable BAR uncached, read registers.
// For an NVMe controller reg 0x08 is VS, so compare it with the kernel's own 'nvme' shell command.

static unsafe class Program
{
    static void Fail(string what, int rc)
    {
        Sys.Print("devprobe: "); Sys.Print(what); Sys.Print(" failed, rc ");
        Sys.PrintI(rc); Sys.Print("\n");
        Sys.Exit(1);
    }

    static void Main()
    {
        ulong* info = stackalloc ulong[16];
        int rc = Sys.DevInfo(0, info);
        if (rc < 0) Fail("DevInfo", rc);

        Sys.Print("devprobe: loc "); Sys.PrintHex(info[0]);
        Sys.Print(" class "); Sys.PrintHex(info[1]);
        Sys.Print(" id "); Sys.PrintHex(info[2]); Sys.Print("\n");

        int bi = -1;
        for (int i = 0; i < 6; i++)
        {
            if (info[10 + i] == 0) continue;
            Sys.Print("  bar "); Sys.PrintI(i);
            Sys.Print(" phys "); Sys.PrintHex(info[4 + i]);
            Sys.Print(" size "); Sys.PrintHex(info[10 + i]); Sys.Print("\n");
            if (bi < 0 && info[4 + i] != 0 && info[10 + i] >= 4096) bi = i;
        }
        if (bi < 0) Fail("no mappable BAR", -1);

        rc = Sys.DevCtl(0, 1);                              // memory decode on, bus master stays off
        if (rc < 0) Fail("DevCtl", rc);

        int bar = Sys.DevBar(0, bi);
        if (bar < 0) Fail("DevBar", bar);

        rc = Sys.MemMap(bar, Abi.MapLow, true);
        if (rc < 0) Fail("MemMap", rc);

        byte* regs = (byte*)Abi.MapLow;
        Reg32 r0 = new Reg32(regs, 0);
        Reg32 r8 = new Reg32(regs, 8);
        uint lo = r0.Read();
        uint vs = r8.Read();

        Sys.Print("  reg[0x00] "); Sys.PrintHex(lo); Sys.Print("\n");
        if (info[1] == 0x010802)
        {
            Sys.Print("  NVMe VS "); Sys.PrintI(vs >> 16); Sys.Print("."); Sys.PrintI((vs >> 8) & 0xFF);
            Sys.Print("  CAP.MQES "); Sys.PrintI((lo & 0xFFFF) + 1); Sys.Print("\n");
        }

        if (lo == 0xFFFFFFFF || lo == 0) Fail("registers read as all ones / zero", -1);

        Sys.Print("devprobe PASS\n");
        Sys.Exit(0);
    }
}