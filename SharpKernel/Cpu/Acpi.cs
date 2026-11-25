// ACPI table parser: RSDP -> XSDT/RSDT -> FADT, MADT, MCFG, HPET.

using SharpKernel.Boot;
using SharpKernel.Console;

namespace SharpKernel.Cpu;

public static unsafe class Acpi
{
    public static bool Ready;
    public static byte* Rsdp;
    public static byte Revision;
    public static byte* Root;
    public static bool RootIsXsdt;
    public static uint TableCount;

    public static byte* Fadt, Madt, Mcfg, Hpet;

    public static bool HasBootArch;
    public static ushort IapcBootArch;
    public static uint PmTimerPort;

    public static ulong LapicAddr;
    public static uint CpuCount, IoApicCount, OverrideCount;

    public static uint McfgCount;
    public static ulong EcamBase;
    public static ushort EcamSegment;
    public static byte EcamStartBus, EcamEndBus;

    public static ulong HpetAddr;

    private static uint Signature(string s) =>
        (uint)s[0] | ((uint)s[1] << 8) | ((uint)s[2] << 16) | ((uint)s[3] << 24);

    private static bool ChecksumValid(byte* p, uint length)
    {
        byte sum = 0;
        for (uint i = 0; i < length; i++) sum += p[i];
        return sum == 0;
    }

    private static bool IsTableValid(byte* table, uint signature)
    {
        if (table == null || *(uint*)table != signature) return false;
        uint length = *(uint*)(table + 4);
        return length >= 36 && ChecksumValid(table, length);
    }

    private static bool GuidEquals(EfiGuid* a, EfiGuid b) =>
        a->Data1 == b.Data1 && a->Data2 == b.Data2 && a->Data3 == b.Data3 &&
        a->D0 == b.D0 && a->D1 == b.D1 && a->D2 == b.D2 && a->D3 == b.D3 &&
        a->D4 == b.D4 && a->D5 == b.D5 && a->D6 == b.D6 && a->D7 == b.D7;

    private static byte* FindRsdp(EfiSystemTable* systemTable)
    {
        EfiGuid acpi20 = EfiGuids.Acpi20();
        EfiGuid acpi10 = EfiGuids.Acpi10();
        byte* fallbackV1 = null;

        for (ulong i = 0; i < systemTable->NumberOfTableEntries; i++)
        {
            EfiConfigurationTable* entry = systemTable->ConfigurationTable + i;
            if (GuidEquals(&entry->VendorGuid, acpi20)) return (byte*)entry->VendorTable;
            if (GuidEquals(&entry->VendorGuid, acpi10)) fallbackV1 = (byte*)entry->VendorTable;
        }

        return fallbackV1;
    }

    public static byte* Table(uint index)
    {
        if (!Ready || index >= TableCount) return null;
        return RootIsXsdt
            ? (byte*)(*(ulong*)(Root + 36 + index * 8))
            : (byte*)(ulong)(*(uint*)(Root + 36 + index * 4));
    }

    public static bool Initialize(EfiSystemTable* systemTable)
    {
        byte* rsdp = FindRsdp(systemTable);
        if (rsdp == null || *(ulong*)rsdp != 0x2052545020445352UL || !ChecksumValid(rsdp, 20))
        {
            return false;
        }

        Rsdp = rsdp;
        Revision = rsdp[15];

        byte* root = null;
        bool isXsdt = false;
        if (Revision >= 2 && ChecksumValid(rsdp, *(uint*)(rsdp + 20)))
        {
            byte* xsdt = (byte*)(*(ulong*)(rsdp + 24));
            if (IsTableValid(xsdt, Signature("XSDT")))
            {
                root = xsdt;
                isXsdt = true;
            }
        }

        if (root == null)
        {
            byte* rsdt = (byte*)(ulong)(*(uint*)(rsdp + 16));
            if (IsTableValid(rsdt, Signature("RSDT"))) root = rsdt;
        }

        if (root == null) return false;

        Root = root;
        RootIsXsdt = isXsdt;
        TableCount = (*(uint*)(root + 4) - 36) / (isXsdt ? 8u : 4u);
        Ready = true;

        uint sFadt = Signature("FACP"), sMadt = Signature("APIC"), sMcfg = Signature("MCFG"), sHpet = Signature("HPET");
        for (uint i = 0; i < TableCount; i++)
        {
            byte* table = Table(i);
            if (table == null) continue;
            uint sig = *(uint*)table;
            if (sig != sFadt && sig != sMadt && sig != sMcfg && sig != sHpet) continue;
            if (!IsTableValid(table, sig)) continue;

            if (sig == sFadt) Fadt = table;
            else if (sig == sMadt) Madt = table;
            else if (sig == sMcfg) Mcfg = table;
            else Hpet = table;
        }

        if (Fadt != null) ParseFadt();
        if (Madt != null) ParseMadt();
        if (Mcfg != null) ParseMcfg();
        if (Hpet != null) HpetAddr = *(ulong*)(Hpet + 44);
        return true;
    }

    private static void ParseFadt()
    {
        uint len = *(uint*)(Fadt + 4);
        if (len >= 80) PmTimerPort = *(uint*)(Fadt + 76);
        if (Fadt[8] >= 2 && len >= 111)
        {
            IapcBootArch = *(ushort*)(Fadt + 109);
            HasBootArch = true;
        }
    }

    private static void ParseMadt()
    {
        uint len = *(uint*)(Madt + 4);
        LapicAddr = *(uint*)(Madt + 36);
        byte* p = Madt + 44;
        byte* end = Madt + len;

        while (p + 2 <= end)
        {
            byte type = p[0], entryLen = p[1];
            if (entryLen < 2 || p + entryLen > end) break;

            if (type == 0) { if ((*(uint*)(p + 4) & 3) != 0) CpuCount++; }
            else if (type == 1) IoApicCount++;
            else if (type == 2) OverrideCount++;
            else if (type == 5) LapicAddr = *(ulong*)(p + 4);
            else if (type == 9) { if ((*(uint*)(p + 8) & 3) != 0) CpuCount++; }

            p += entryLen;
        }
    }

    private static void ParseMcfg()
    {
        uint len = *(uint*)(Mcfg + 4);
        if (len < 60) return;
        McfgCount = (len - 44) / 16;
        byte* entry = Mcfg + 44;
        EcamBase = *(ulong*)entry;
        EcamSegment = *(ushort*)(entry + 8);
        EcamStartBus = entry[10];
        EcamEndBus = entry[11];
    }

    public static byte* MadtEntry(byte type, uint index)
    {
        if (Madt == null) return null;
        byte* p = Madt + 44;
        byte* end = Madt + *(uint*)(Madt + 4);
        uint n = 0;

        while (p + 2 <= end)
        {
            byte entryLen = p[1];
            if (entryLen < 2 || p + entryLen > end) break;
            if (p[0] == type)
            {
                if (n == index) return p;
                n++;
            }
            p += entryLen;
        }
        return null;
    }

    public static ulong IoApicAddr(uint index) { byte* p = MadtEntry(1, index); return p == null ? 0 : *(uint*)(p + 4); }
    public static uint IoApicGsiBase(uint index) { byte* p = MadtEntry(1, index); return p == null ? 0 : *(uint*)(p + 8); }
    public static byte IoApicId(uint index) { byte* p = MadtEntry(1, index); return p == null ? (byte)0 : p[2]; }

    public static uint IrqToGsi(byte irq, out ushort flags)
    {
        for (uint i = 0; ; i++)
        {
            byte* p = MadtEntry(2, i);
            if (p == null) break;
            if (p[3] == irq)
            {
                flags = *(ushort*)(p + 8);
                return *(uint*)(p + 4);
            }
        }
        flags = 0;
        return irq;
    }

    private static void WriteAsciiChars(byte* p, int count)
    {
        char* buf = stackalloc char[16];
        int n = count < 15 ? count : 15;
        for (int i = 0; i < n; i++) buf[i] = (char)p[i];
        buf[n] = '\0';
        KernelConsole.WriteRaw(buf);
    }

    private static string YesNo(bool value) => value ? "yes" : "NO";

    public static void Dump()
    {
        if (!Ready) { KernelConsole.Write("  no ACPI tables found\n"); return; }

        KernelConsole.Write("  RSDP  : "); KernelConsole.WriteHex((ulong)Rsdp);
        KernelConsole.Write("  rev "); KernelConsole.WriteDecimal(Revision);
        KernelConsole.Write("  OEM "); WriteAsciiChars(Rsdp + 9, 6); KernelConsole.Write("\n");
        KernelConsole.Write(RootIsXsdt ? "  XSDT  : " : "  RSDT  : "); KernelConsole.WriteHex((ulong)Root);
        KernelConsole.Write("  "); KernelConsole.WriteDecimal(TableCount); KernelConsole.Write(" tables\n");

        KernelConsole.Write("  tables: ");
        for (uint i = 0; i < TableCount; i++)
        {
            byte* t = Table(i);
            if (t == null) continue;
            WriteAsciiChars(t, 4); KernelConsole.Write(" ");
        }
        KernelConsole.Write("\n");

        if (Fadt != null)
        {
            KernelConsole.Write("  FADT  : rev "); KernelConsole.WriteDecimal(Fadt[8]);
            KernelConsole.Write(", PM timer port "); KernelConsole.WriteHex(PmTimerPort); KernelConsole.Write("\n");
            if (HasBootArch)
            {
                KernelConsole.Write("  boot arch "); KernelConsole.WriteHex(IapcBootArch);
                KernelConsole.Write(": legacy devs "); KernelConsole.Write(YesNo((IapcBootArch & 1) != 0));
                KernelConsole.Write(", 8042 "); KernelConsole.Write(YesNo((IapcBootArch & 2) != 0));
                KernelConsole.Write(", MSI "); KernelConsole.Write((IapcBootArch & 8) != 0 ? "NOT supported" : "ok");
                KernelConsole.Write("\n");
            }
        }
        else KernelConsole.Write("  FADT  : missing\n");

        if (Madt != null)
        {
            KernelConsole.Write("  MADT  : LAPIC "); KernelConsole.WriteHex(LapicAddr);
            KernelConsole.Write(", "); KernelConsole.WriteDecimal(CpuCount); KernelConsole.Write(" cpus, ");
            KernelConsole.WriteDecimal(IoApicCount); KernelConsole.Write(" ioapics, ");
            KernelConsole.WriteDecimal(OverrideCount); KernelConsole.Write(" overrides (see 'madt')\n");
        }
        else KernelConsole.Write("  MADT  : missing\n");

        if (Mcfg != null)
        {
            for (uint i = 0; i < McfgCount; i++)
            {
                byte* e = Mcfg + 44 + i * 16;
                KernelConsole.Write("  MCFG  : ECAM "); KernelConsole.WriteHex(*(ulong*)e);
                KernelConsole.Write(" seg "); KernelConsole.WriteDecimal(*(ushort*)(e + 8));
                KernelConsole.Write(" bus "); KernelConsole.WriteDecimal(e[10]); KernelConsole.Write("-");
                KernelConsole.WriteDecimal(e[11]); KernelConsole.Write("\n");
            }
        }
        else KernelConsole.Write("  MCFG  : missing\n");

        KernelConsole.Write("  HPET  : ");
        if (HpetAddr != 0) KernelConsole.WriteHex(HpetAddr); else KernelConsole.Write("none");
        KernelConsole.Write("\n");
    }

    public static void DumpMadt()
    {
        if (Madt == null) { KernelConsole.Write("  no MADT\n"); return; }

        KernelConsole.Write("  LAPIC "); KernelConsole.WriteHex(LapicAddr);
        KernelConsole.Write("  dual 8259: "); KernelConsole.Write(YesNo((*(uint*)(Madt + 40) & 1) != 0)); KernelConsole.Write("\n");

        KernelConsole.Write("  cpus (apic id):");
        for (uint i = 0; ; i++)
        {
            byte* p = MadtEntry(0, i);
            if (p == null) break;
            if ((*(uint*)(p + 4) & 3) == 0) continue;
            KernelConsole.Write(" "); KernelConsole.WriteDecimal(p[3]);
        }
        for (uint i = 0; ; i++)
        {
            byte* p = MadtEntry(9, i);
            if (p == null) break;
            if ((*(uint*)(p + 8) & 3) == 0) continue;
            KernelConsole.Write(" x"); KernelConsole.WriteDecimal(*(uint*)(p + 4));
        }
        KernelConsole.Write("\n");

        for (uint i = 0; ; i++)
        {
            byte* p = MadtEntry(1, i);
            if (p == null) break;
            KernelConsole.Write("  ioapic id "); KernelConsole.WriteDecimal(p[2]);
            KernelConsole.Write(" at "); KernelConsole.WriteHex(*(uint*)(p + 4));
            KernelConsole.Write(" gsi base "); KernelConsole.WriteDecimal(*(uint*)(p + 8)); KernelConsole.Write("\n");
        }
        for (uint i = 0; ; i++)
        {
            byte* p = MadtEntry(2, i);
            if (p == null) break;
            KernelConsole.Write("  override irq "); KernelConsole.WriteDecimal(p[3]);
            KernelConsole.Write(" -> gsi "); KernelConsole.WriteDecimal(*(uint*)(p + 4));
            KernelConsole.Write(" flags "); KernelConsole.WriteHex(*(ushort*)(p + 8)); KernelConsole.Write("\n");
        }
        for (uint i = 0; ; i++)
        {
            byte* p = MadtEntry(4, i);
            if (p == null) break;
            KernelConsole.Write("  nmi cpu "); KernelConsole.WriteHex(p[2]);
            KernelConsole.Write(" lint "); KernelConsole.WriteDecimal(p[5]); KernelConsole.Write("\n");
        }
    }
}
