// Pci.cs - step 5: PCI config space via ECAM (MCFG), legacy 0xCF8/0xCFC as fallback.
//
// Works before ExitBootServices (firmware map covers ECAM) and after (our identity map covers
// everything below 4 GiB as uncached). Needs Acpi.Init() and Cpu.Prepare() done.
// Enumeration is brute force over bus/device/function: simple and robust on UEFI machines,
// where the firmware has already assigned bus numbers.

static unsafe class Pci
{
    public static bool UseEcam;
    public static uint Functions, UsbCount, XhciCount;

    static uint lines;

    public static bool XhciFound;
    public static uint XhciBus, XhciDev, XhciFn;

    public static void Init()
    {
        UseEcam = Acpi.Ready && Acpi.Mcfg != null && Acpi.McfgCount > 0;
    }

    // ------------------------------------------------------------ config access

    static uint* Ecam(uint bus, uint dev, uint fn, uint off)
    {
        for (uint i = 0; i < Acpi.McfgCount; i++)
        {
            byte* e = Acpi.Mcfg + 44 + i * 16;
            if (*(ushort*)(e + 8) != 0) continue;                    // segment 0 only
            uint first = e[10], last = e[11];
            if (bus < first || bus > last) continue;
            ulong a = *(ulong*)e;
            a += ((ulong)(bus - first) << 20) | ((ulong)dev << 15) | ((ulong)fn << 12) | (ulong)(off & 0xFFC);
            return (uint*)a;
        }
        return null;
    }

    public static uint Read32(uint bus, uint dev, uint fn, uint off)
    {
        if (UseEcam)
        {
            uint* p = Ecam(bus, dev, fn, off);
            return p == null ? 0xFFFFFFFFu : *p;
        }
        if (bus > 255) return 0xFFFFFFFFu;
        Cpu.Out32(0xCF8, 0x80000000u | (bus << 16) | (dev << 11) | (fn << 8) | (off & 0xFC));
        return Cpu.In32(0xCFC);
    }

    public static void Write32(uint bus, uint dev, uint fn, uint off, uint v)
    {
        if (UseEcam)
        {
            uint* p = Ecam(bus, dev, fn, off);
            if (p != null) *p = v;
            return;
        }
        Cpu.Out32(0xCF8, 0x80000000u | (bus << 16) | (dev << 11) | (fn << 8) | (off & 0xFC));
        Cpu.Out32(0xCFC, v);
    }

    // ------------------------------------------------------------ names

    static string Vendor(uint v)
    {
        if (v == 0x8086) return "Intel";
        if (v == 0x1022) return "AMD";
        if (v == 0x1002) return "AMD/ATI";
        if (v == 0x10DE) return "NVIDIA";
        if (v == 0x10EC) return "Realtek";
        if (v == 0x14C3) return "MediaTek";
        if (v == 0x168C) return "Atheros";
        if (v == 0x17CB) return "Qualcomm";
        if (v == 0x14E4) return "Broadcom";
        if (v == 0x1B36 || v == 0x1AF4) return "Red Hat/QEMU";
        if (v == 0x1234) return "QEMU";
        if (v == 0x144D) return "Samsung";
        if (v == 0x15B7) return "SanDisk";
        if (v == 0x1987) return "Phison";
        if (v == 0x1C5C) return "SK hynix";
        if (v == 0x1E0F) return "KIOXIA";
        if (v == 0x2646) return "Kingston";
        if (v == 0x1217) return "O2 Micro";
        return "";
    }

    static string UsbName(uint pif)
    {
        if (pif == 0x00) return "USB UHCI";
        if (pif == 0x10) return "USB OHCI";
        if (pif == 0x20) return "USB EHCI";
        if (pif == 0x30) return "USB xHCI";
        if (pif == 0xFE) return "USB device port";
        return "USB";
    }

    static string ClassName(uint cls, uint sub, uint pif)
    {
        uint cs = (cls << 8) | sub;
        if (cs == 0x0100) return "SCSI storage";
        if (cs == 0x0101) return "IDE controller";
        if (cs == 0x0106) return "SATA controller";
        if (cs == 0x0108) return "NVMe controller";
        if (cls == 0x01) return "storage";
        if (cs == 0x0200) return "Ethernet";
        if (cs == 0x0280) return "network (other)";
        if (cls == 0x02) return "network";
        if (cs == 0x0300) return "VGA display";
        if (cs == 0x0302) return "3D display";
        if (cls == 0x03) return "display";
        if (cs == 0x0403) return "HD audio";
        if (cls == 0x04) return "multimedia";
        if (cls == 0x05) return "memory controller";
        if (cs == 0x0600) return "host bridge";
        if (cs == 0x0601) return "ISA/LPC bridge";
        if (cs == 0x0604) return "PCI-PCI bridge";
        if (cls == 0x06) return "bridge";
        if (cls == 0x07) return "communication";
        if (cs == 0x0805) return "SD host";
        if (cls == 0x08) return "system peripheral";
        if (cls == 0x09) return "input device";
        if (cls == 0x0B) return "processor";
        if (cs == 0x0C03) return UsbName(pif);
        if (cs == 0x0C05) return "SMBus";
        if (cls == 0x0C) return "serial bus";
        if (cls == 0x0D) return "wireless";
        if (cls == 0x10) return "encryption";
        if (cls == 0x11) return "signal processing";
        return "device";
    }

    // ------------------------------------------------------------ printing

    public static void HexN(uint v, int digits)
    {
        char* b = stackalloc char[10];
        for (int i = 0; i < digits; i++)
        {
            int n = (int)((v >> ((digits - 1 - i) * 4)) & 0xF);
            b[i] = (char)(n < 10 ? '0' + n : 'A' + (n - 10));
        }
        b[digits] = '\0';
        Efi.PrintRaw(b);
    }

    static void PrintLoc(uint bus, uint dev, uint fn, uint id, uint cc)
    {
        Efi.Print("  ");
        HexN(bus, 2); Efi.Print(":"); HexN(dev, 2); Efi.Print("."); HexN(fn, 1);
        Efi.Print(" "); HexN(id & 0xFFFF, 4); Efi.Print(":"); HexN(id >> 16, 4);
        Efi.Print(" "); HexN(cc >> 24, 2); HexN((cc >> 16) & 0xFF, 2);
        Efi.Print("."); HexN((cc >> 8) & 0xFF, 2); Efi.Print(" ");
    }

    static void Line(bool pause)
    {
        lines++;
        if (pause && lines % 22 == 0)
        {
            Efi.Print("  -- press a key --");
            Efi.WaitKey();
            Efi.Print("\r                  \r");
        }
    }

    static void PrintCapName(uint id)
    {
        if (id == 0x01) Efi.Print("PM");
        else if (id == 0x05) Efi.Print("MSI");
        else if (id == 0x10) Efi.Print("PCIe");
        else if (id == 0x11) Efi.Print("MSI-X");
        else HexN(id, 2);
    }

    static void UsbDetail(uint bus, uint dev, uint fn, uint pif)
    {
        uint cmd = Read32(bus, dev, fn, 4);
        uint b0 = Read32(bus, dev, fn, 0x10);

        Efi.Print("    bar0 : ");
        ulong bar = 0; bool isMem = false;
        if ((b0 & 1) != 0)
        {
            Efi.Print("I/O "); Efi.PrintHex(b0 & 0xFFFFFFFCUL);
        }
        else
        {
            uint t = (b0 >> 1) & 3;
            bar = b0 & 0xFFFFFFF0UL;
            if (t == 2) bar |= (ulong)Read32(bus, dev, fn, 0x14) << 32;
            isMem = true;
            Efi.PrintHex(bar);
            Efi.Print(t == 2 ? "  (64-bit mem)" : "  (32-bit mem)");
        }
        Efi.Print("\n");

        if (isMem && pif == 0x30)
        {
            Efi.Print("    dbg  : exited="); Efi.Print(Efi.Exited ? "yes" : "NO");
            Efi.Print(" pml4="); Efi.PrintHex(Paging.Pml4); Efi.Print("\n");

            PageResult rc = Efi.Exited ? Paging.MapMmio(bar, 0x10000) : PageResult.NotReady;
            if (rc == PageResult.Ok)
            {
                byte* x = (byte*)bar;
                uint cap0 = *(uint*)x;
                uint hcs1 = *(uint*)(x + 4);
                Efi.Print("    regs : caplen "); Efi.PrintDec(cap0 & 0xFF);
                Efi.Print("  hciversion "); Efi.PrintHex(cap0 >> 16);
                Efi.Print("  slots "); Efi.PrintDec(hcs1 & 0xFF);
                Efi.Print("  ports "); Efi.PrintDec(hcs1 >> 24); Efi.Print("\n");
            }
            else
            {
                Efi.Print("    regs : map failed rc="); Efi.PrintDec((uint)rc); Efi.Print("\n");
            }
        }

        uint il = Read32(bus, dev, fn, 0x3C);
        Efi.Print("    cmd  : "); HexN(cmd & 0xFFFF, 4);
        Efi.Print((cmd & 2) != 0 ? " mem-decode" : " NO-mem-decode");
        Efi.Print((cmd & 4) != 0 ? " bus-master" : " NO-bus-master");
        Efi.Print("   irq line "); Efi.PrintDec(il & 0xFF);
        Efi.Print(" pin "); Efi.PrintDec((il >> 8) & 0xFF); Efi.Print("\n");

        Efi.Print("    caps :");
        if (((cmd >> 16) & 0x10) != 0)                                 // status bit 4: capability list
        {
            uint ptr = Read32(bus, dev, fn, 0x34) & 0xFC;
            for (int guard = 0; guard < 48 && ptr >= 0x40; guard++)
            {
                uint hdr = Read32(bus, dev, fn, ptr);
                Efi.Print(" "); PrintCapName(hdr & 0xFF);
                ptr = (hdr >> 8) & 0xFC;
            }
        }
        Efi.Print("\n");
    }

    // ------------------------------------------------------------ walk
    // mode 0 = list everything, 1 = USB controllers with details, 2 = only count

    static void Walk(int mode, bool pause)
    {
        Functions = 0; UsbCount = 0; XhciCount = 0; lines = 0; XhciFound = false;

        for (uint bus = 0; bus < 256; bus++)
        {
            for (uint dev = 0; dev < 32; dev++)
            {
                uint id0 = Read32(bus, dev, 0, 0);
                if ((id0 & 0xFFFF) == 0xFFFF) continue;

                uint ht = (Read32(bus, dev, 0, 0x0C) >> 16) & 0xFF;
                uint nf = (ht & 0x80) != 0 ? 8u : 1u;

                for (uint fn = 0; fn < nf; fn++)
                {
                    uint id = Read32(bus, dev, fn, 0);
                    if ((id & 0xFFFF) == 0xFFFF) continue;

                    uint cc = Read32(bus, dev, fn, 8);
                    uint cls = cc >> 24, sub = (cc >> 16) & 0xFF, pif = (cc >> 8) & 0xFF;
                    bool usb = cls == 0x0C && sub == 0x03;

                    Functions++;
                    if (usb)
                    {
                        UsbCount++;
                        if (pif == 0x30)
                        {
                            XhciCount++;
                            if (!XhciFound) { XhciFound = true; XhciBus = bus; XhciDev = dev; XhciFn = fn; }
                        }
                    }
                    if (mode == 2) continue;
                    if (mode == 1 && !usb) continue;

                    PrintLoc(bus, dev, fn, id, cc);
                    string vn = Vendor(id & 0xFFFF);
                    Efi.Print(vn);
                    for (int p = vn.Length; p < 13; p++) Efi.Print(" ");
                    Efi.Print(ClassName(cls, sub, pif));
                    Efi.Print("\n");
                    Line(pause);

                    if (mode == 1) { UsbDetail(bus, dev, fn, pif); Line(pause); Line(pause); Line(pause); }
                }
            }
        }
    }

    public static uint Scan() { Walk(2, false); return Functions; }

    public static void Dump()
    {
        Efi.Print("  config access: "); Efi.Print(UseEcam ? "ECAM (MCFG)\n" : "legacy 0xCF8/0xCFC\n");
        Walk(0, !Efi.Exited);
        Efi.Print("  "); Efi.PrintDec(Functions); Efi.Print(" functions, ");
        Efi.PrintDec(UsbCount); Efi.Print(" USB controllers (");
        Efi.PrintDec(XhciCount); Efi.Print(" xHCI)\n");
    }

    public static void DumpUsb()
    {
        Walk(1, !Efi.Exited);
        if (UsbCount == 0) Efi.Print("  no USB controllers found\n");
    }

    // bus<<16 | dev<<8 | fn of the n-th xHCI controller, or 0xFFFFFFFF.
    public static uint NthXhci(uint n)
    {
        uint seen = 0;
        for (uint bus = 0; bus < 256; bus++)
            for (uint dev = 0; dev < 32; dev++)
            {
                if ((Read32(bus, dev, 0, 0) & 0xFFFF) == 0xFFFF) continue;
                uint ht = (Read32(bus, dev, 0, 0x0C) >> 16) & 0xFF;
                uint nf = (ht & 0x80) != 0 ? 8u : 1u;
                for (uint fn = 0; fn < nf; fn++)
                {
                    if ((Read32(bus, dev, fn, 0) & 0xFFFF) == 0xFFFF) continue;
                    if ((Read32(bus, dev, fn, 8) >> 8) != 0x0C0330) continue;
                    if (seen == n) return (bus << 16) | (dev << 8) | fn;
                    seen++;
                }
            }
        return 0xFFFFFFFF;
    }
}