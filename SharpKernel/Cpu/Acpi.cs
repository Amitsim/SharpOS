// Acpi.cs - step 3: RSDP -> XSDT/RSDT -> FADT, MADT, MCFG, HPET.
//
// Tables are read in place (AcpiReclaim memory is never freed by ClaimMemory), so the
// pointers stay valid before and after ExitBootServices and under our identity map.
// Fields may be unaligned; x86 does not care.

static unsafe class Acpi
{
    public static bool Ready;
    public static byte* Rsdp;
    public static byte Revision;            // RSDP revision: 0 = ACPI 1.0 (RSDT only), 2+ = XSDT
    public static byte* Root;               // XSDT or RSDT
    public static bool RootIsXsdt;
    public static uint TableCount;

    public static byte* Fadt, Madt, Mcfg, Hpet;

    // FADT
    public static bool HasBootArch;
    public static ushort IapcBootArch;      // bit0 legacy devs, bit1 8042, bit3 no MSI, ...
    public static uint PmTimerPort;         // 3.579545 MHz counter, handy for calibration; 0 = none

    // MADT
    public static ulong LapicAddr;
    public static uint CpuCount, IoApicCount, OverrideCount;

    // MCFG (first entry; use McfgCount + Mcfg to walk all)
    public static uint McfgCount;
    public static ulong EcamBase;
    public static ushort EcamSegment;
    public static byte EcamStartBus, EcamEndBus;

    // HPET
    public static ulong HpetAddr;

    // ------------------------------------------------------------ helpers

    static uint Sig(string s) =>
        (uint)s[0] | ((uint)s[1] << 8) | ((uint)s[2] << 16) | ((uint)s[3] << 24);

    static bool SumOk(byte* p, uint len)
    {
        byte s = 0;
        for (uint i = 0; i < len; i++) s += p[i];
        return s == 0;
    }

    static bool Valid(byte* t, uint sig)
    {
        if (t == null || *(uint*)t != sig) return false;
        uint len = *(uint*)(t + 4);
        return len >= 36 && SumOk(t, len);
    }

    static bool GuidEq(EfiGuid* a, EfiGuid b) =>
        a->Data1 == b.Data1 && a->Data2 == b.Data2 && a->Data3 == b.Data3 &&
        a->D0 == b.D0 && a->D1 == b.D1 && a->D2 == b.D2 && a->D3 == b.D3 &&
        a->D4 == b.D4 && a->D5 == b.D5 && a->D6 == b.D6 && a->D7 == b.D7;

    static byte* FindRsdp()
    {
        EfiSystemTable* st = Efi.ST;
        EfiGuid g20 = EfiGuids.Acpi20();
        EfiGuid g10 = EfiGuids.Acpi10();
        byte* v1 = null;
        for (ulong i = 0; i < st->NumberOfTableEntries; i++)
        {
            EfiConfigurationTable* t = st->ConfigurationTable + i;
            if (GuidEq(&t->VendorGuid, g20)) return (byte*)t->VendorTable;
            if (GuidEq(&t->VendorGuid, g10)) v1 = (byte*)t->VendorTable;
        }
        return v1;
    }

    // i-th table pointer from the XSDT/RSDT, or null.
    public static byte* Table(uint i)
    {
        if (!Ready || i >= TableCount) return null;
        if (RootIsXsdt) return (byte*)(*(ulong*)(Root + 36 + i * 8));
        return (byte*)(ulong)(*(uint*)(Root + 36 + i * 4));
    }

    // ------------------------------------------------------------ init

    // Works before or after ExitBootServices (only reads the configuration table + tables).
    public static bool Init()
    {
        byte* r = FindRsdp();
        if (r == null) return false;
        if (*(ulong*)r != 0x2052545020445352UL) return false;       // "RSD PTR "
        if (!SumOk(r, 20)) return false;

        Rsdp = r;
        Revision = r[15];

        byte* root = null;
        bool xsdt = false;
        if (Revision >= 2 && SumOk(r, *(uint*)(r + 20)))
        {
            byte* x = (byte*)(*(ulong*)(r + 24));
            if (Valid(x, Sig("XSDT"))) { root = x; xsdt = true; }
        }
        if (root == null)
        {
            byte* rs = (byte*)(ulong)(*(uint*)(r + 16));
            if (Valid(rs, Sig("RSDT"))) root = rs;
        }
        if (root == null) return false;

        Root = root;
        RootIsXsdt = xsdt;
        TableCount = (*(uint*)(root + 4) - 36) / (xsdt ? 8u : 4u);
        Ready = true;

        uint sFadt = Sig("FACP"), sMadt = Sig("APIC"), sMcfg = Sig("MCFG"), sHpet = Sig("HPET");
        for (uint i = 0; i < TableCount; i++)
        {
            byte* t = Table(i);
            if (t == null) continue;
            uint s = *(uint*)t;
            if (s != sFadt && s != sMadt && s != sMcfg && s != sHpet) continue;
            if (!Valid(t, s)) continue;
            if (s == sFadt) Fadt = t;
            else if (s == sMadt) Madt = t;
            else if (s == sMcfg) Mcfg = t;
            else Hpet = t;
        }

        if (Fadt != null) ParseFadt();
        if (Madt != null) ParseMadt();
        if (Mcfg != null) ParseMcfg();
        if (Hpet != null) HpetAddr = *(ulong*)(Hpet + 44);          // GAS address field
        return true;
    }

    static void ParseFadt()
    {
        uint len = *(uint*)(Fadt + 4);
        if (len >= 80) PmTimerPort = *(uint*)(Fadt + 76);
        if (Fadt[8] >= 2 && len >= 111)
        {
            IapcBootArch = *(ushort*)(Fadt + 109);
            HasBootArch = true;
        }
    }

    static void ParseMadt()
    {
        uint len = *(uint*)(Madt + 4);
        LapicAddr = *(uint*)(Madt + 36);
        byte* p = Madt + 44;
        byte* e = Madt + len;
        while (p + 2 <= e)
        {
            byte type = p[0], l = p[1];
            if (l < 2 || p + l > e) break;

            if (type == 0) { if ((*(uint*)(p + 4) & 3) != 0) CpuCount++; }          // local APIC
            else if (type == 1) IoApicCount++;
            else if (type == 2) OverrideCount++;
            else if (type == 5) LapicAddr = *(ulong*)(p + 4);                         // 64-bit address override
            else if (type == 9) { if ((*(uint*)(p + 8) & 3) != 0) CpuCount++; }     // x2APIC

            p += l;
        }
    }

    static void ParseMcfg()
    {
        uint len = *(uint*)(Mcfg + 4);
        if (len < 60) return;
        McfgCount = (len - 44) / 16;
        byte* e = Mcfg + 44;
        EcamBase = *(ulong*)e;
        EcamSegment = *(ushort*)(e + 8);
        EcamStartBus = e[10];
        EcamEndBus = e[11];
    }

    // ------------------------------------------------------------ MADT queries (for the APIC step)

    // idx-th MADT entry of the given type (0 = LAPIC, 1 = IOAPIC, 2 = override, 4 = NMI, ...), or null.
    public static byte* MadtEntry(byte type, uint idx)
    {
        if (Madt == null) return null;
        byte* p = Madt + 44;
        byte* e = Madt + *(uint*)(Madt + 4);
        uint n = 0;
        while (p + 2 <= e)
        {
            byte l = p[1];
            if (l < 2 || p + l > e) break;
            if (p[0] == type) { if (n == idx) return p; n++; }
            p += l;
        }
        return null;
    }

    public static ulong IoApicAddr(uint idx) { byte* p = MadtEntry(1, idx); return p == null ? 0 : *(uint*)(p + 4); }
    public static uint IoApicGsiBase(uint idx) { byte* p = MadtEntry(1, idx); return p == null ? 0 : *(uint*)(p + 8); }
    public static byte IoApicId(uint idx) { byte* p = MadtEntry(1, idx); return p == null ? (byte)0 : p[2]; }

    // ISA IRQ -> global system interrupt. flags: bits 0-1 polarity (0 default/high, 1 high, 3 low),
    // bits 2-3 trigger (0 default/edge, 1 edge, 3 level). No override entry = identity, flags 0.
    public static uint IrqToGsi(byte irq, ushort* flags)
    {
        for (uint i = 0; ; i++)
        {
            byte* p = MadtEntry(2, i);
            if (p == null) break;
            if (p[3] == irq) { *flags = *(ushort*)(p + 8); return *(uint*)(p + 4); }
        }
        *flags = 0;
        return irq;
    }

    // ------------------------------------------------------------ dump (shell: acpi, madt)

    static void PrintChars(byte* p, int n)
    {
        char* b = stackalloc char[16];
        for (int i = 0; i < n && i < 15; i++) b[i] = (char)p[i];
        b[n < 15 ? n : 15] = '\0';
        Efi.PrintRaw(b);
    }

    static string YesNo(bool v) => v ? "yes" : "NO";

    public static void Dump()
    {
        if (!Ready) { Efi.Print("  no ACPI tables found\n"); return; }

        Efi.Print("  RSDP  : "); Efi.PrintHex((ulong)Rsdp);
        Efi.Print("  rev "); Efi.PrintDec(Revision);
        Efi.Print("  OEM "); PrintChars(Rsdp + 9, 6); Efi.Print("\n");
        Efi.Print(RootIsXsdt ? "  XSDT  : " : "  RSDT  : "); Efi.PrintHex((ulong)Root);
        Efi.Print("  "); Efi.PrintDec(TableCount); Efi.Print(" tables\n");

        Efi.Print("  tables: ");
        for (uint i = 0; i < TableCount; i++)
        {
            byte* t = Table(i);
            if (t == null) continue;
            PrintChars(t, 4); Efi.Print(" ");
        }
        Efi.Print("\n");

        if (Fadt != null)
        {
            Efi.Print("  FADT  : rev "); Efi.PrintDec(Fadt[8]);
            Efi.Print(", PM timer port "); Efi.PrintHex(PmTimerPort); Efi.Print("\n");
            if (HasBootArch)
            {
                Efi.Print("  boot arch "); Efi.PrintHex(IapcBootArch);
                Efi.Print(": legacy devs "); Efi.Print(YesNo((IapcBootArch & 1) != 0));
                Efi.Print(", 8042 "); Efi.Print(YesNo((IapcBootArch & 2) != 0));
                Efi.Print(", MSI "); Efi.Print((IapcBootArch & 8) != 0 ? "NOT supported" : "ok");
                Efi.Print("\n");
            }
        }
        else Efi.Print("  FADT  : missing\n");

        if (Madt != null)
        {
            Efi.Print("  MADT  : LAPIC "); Efi.PrintHex(LapicAddr);
            Efi.Print(", "); Efi.PrintDec(CpuCount); Efi.Print(" cpus, ");
            Efi.PrintDec(IoApicCount); Efi.Print(" ioapics, ");
            Efi.PrintDec(OverrideCount); Efi.Print(" overrides (see 'madt')\n");
        }
        else Efi.Print("  MADT  : missing\n");

        if (Mcfg != null)
        {
            for (uint i = 0; i < McfgCount; i++)
            {
                byte* e = Mcfg + 44 + i * 16;
                Efi.Print("  MCFG  : ECAM "); Efi.PrintHex(*(ulong*)e);
                Efi.Print(" seg "); Efi.PrintDec(*(ushort*)(e + 8));
                Efi.Print(" bus "); Efi.PrintDec(e[10]); Efi.Print("-"); Efi.PrintDec(e[11]);
                Efi.Print("\n");
            }
        }
        else Efi.Print("  MCFG  : missing\n");

        Efi.Print("  HPET  : ");
        if (HpetAddr != 0) Efi.PrintHex(HpetAddr); else Efi.Print("none");
        Efi.Print("\n");
    }

    public static void DumpMadt()
    {
        if (Madt == null) { Efi.Print("  no MADT\n"); return; }

        Efi.Print("  LAPIC "); Efi.PrintHex(LapicAddr);
        Efi.Print("  dual 8259: "); Efi.Print(YesNo((*(uint*)(Madt + 40) & 1) != 0)); Efi.Print("\n");

        Efi.Print("  cpus (apic id):");
        for (uint i = 0; ; i++)
        {
            byte* p = MadtEntry(0, i);
            if (p == null) break;
            if ((*(uint*)(p + 4) & 3) == 0) continue;
            Efi.Print(" "); Efi.PrintDec(p[3]);
        }
        for (uint i = 0; ; i++)
        {
            byte* p = MadtEntry(9, i);
            if (p == null) break;
            if ((*(uint*)(p + 8) & 3) == 0) continue;
            Efi.Print(" x"); Efi.PrintDec(*(uint*)(p + 4));
        }
        Efi.Print("\n");

        for (uint i = 0; ; i++)
        {
            byte* p = MadtEntry(1, i);
            if (p == null) break;
            Efi.Print("  ioapic id "); Efi.PrintDec(p[2]);
            Efi.Print(" at "); Efi.PrintHex(*(uint*)(p + 4));
            Efi.Print(" gsi base "); Efi.PrintDec(*(uint*)(p + 8)); Efi.Print("\n");
        }
        for (uint i = 0; ; i++)
        {
            byte* p = MadtEntry(2, i);
            if (p == null) break;
            Efi.Print("  override irq "); Efi.PrintDec(p[3]);
            Efi.Print(" -> gsi "); Efi.PrintDec(*(uint*)(p + 4));
            Efi.Print(" flags "); Efi.PrintHex(*(ushort*)(p + 8)); Efi.Print("\n");
        }
        for (uint i = 0; ; i++)
        {
            byte* p = MadtEntry(4, i);
            if (p == null) break;
            Efi.Print("  nmi cpu "); Efi.PrintHex(p[2]);
            Efi.Print(" lint "); Efi.PrintDec(p[5]); Efi.Print("\n");
        }
    }
}