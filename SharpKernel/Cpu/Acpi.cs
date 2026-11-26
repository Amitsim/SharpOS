// ACPI table parser: RSDP -> XSDT/RSDT -> FADT, MADT, MCFG, HPET.

using SharpKernel.Boot;
using SharpKernel.Console;

namespace SharpKernel.Cpu;

/// <summary>
/// Resolved ACPI MADT Global System Interrupt (GSI) routing entry for an ISA IRQ.
/// </summary>
internal readonly struct IrqRoute
{
    /// <summary>Global System Interrupt number.</summary>
    public uint Gsi { get; }
    /// <summary>Raw ACPI MADT MPS INTI polarity and trigger-mode flags.</summary>
    public ushort Flags { get; }
    /// <summary>Initializes a new <see cref="IrqRoute"/>.</summary>
    public IrqRoute(uint gsi, ushort flags)
    {
        Gsi = gsi;
        Flags = flags;
    }
    /// <summary>Gets whether the interrupt polarity is active-low.</summary>
    public bool IsActiveLow => (Flags & 3) == 3;
    /// <summary>Gets whether the interrupt trigger mode is level-triggered.</summary>
    public bool IsLevelTriggered => ((Flags >> 2) & 3) == 3;
}
/// <summary>ACPI table discovery and parser (RSDP, XSDT/RSDT, FADT, MADT, MCFG, and HPET).</summary>
internal static unsafe class Acpi
{
    public static bool IsReady { get; private set; }
    public static byte* Rsdp { get; private set; }
    public static byte Revision { get; private set; }
    public static byte* Root { get; private set; }
    public static bool IsRootXsdt { get; private set; }
    public static uint TableCount { get; private set; }

    public static byte* Fadt { get; private set; }
    public static byte* Madt { get; private set; }
    public static byte* Mcfg { get; private set; }
    public static byte* Hpet { get; private set; }

    public static bool HasBootArch { get; private set; }
    public static ushort IapcBootArch { get; private set; }
    public static uint PowerManagementTimerPort { get; private set; }

    public static ulong LapicAddress { get; private set; }
    public static uint CpuCount { get; private set; }
    public static uint IoApicCount { get; private set; }
    public static uint OverrideCount { get; private set; }

    public static uint McfgCount { get; private set; }
    public static ulong EcamBase { get; private set; }
    public static ushort EcamSegment { get; private set; }
    public static byte EcamStartBus { get; private set; }
    public static byte EcamEndBus { get; private set; }

    public static ulong HpetAddress { get; private set; }

    private static uint GetSignature(string s) =>
        (uint)s[0] | ((uint)s[1] << 8) | ((uint)s[2] << 16) | ((uint)s[3] << 24);

    private static bool ChecksumValid(byte* p, uint length)
    {
        byte sum = 0;
        for (uint i = 0; i < length; i++)
            sum += p[i];

        return sum == 0;
    }

    private static bool IsTableValid(byte* table, uint signature)
    {
        if (table == null || *(uint*)table != signature)
            return false;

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
            if (GuidEquals(&entry->VendorGuid, acpi20)) 
                return (byte*)entry->VendorTable;

            if (GuidEquals(&entry->VendorGuid, acpi10))
                fallbackV1 = (byte*)entry->VendorTable;
        }

        return fallbackV1;
    }

    /// <summary>Returns the physical pointer to the ACPI description table at <paramref name="index"/>, or <c>null</c> if out of range.</summary>
    public static byte* GetTable(uint index)
    {
        if (!IsReady || index >= TableCount) return null;
        return IsRootXsdt
            ? (byte*)(*(ulong*)(Root + 36 + index * 8))
            : (byte*)(ulong)(*(uint*)(Root + 36 + index * 4));
    }

    /// <summary>Locates the ACPI RSDP in UEFI configuration tables and parses FADT, MADT, MCFG, and HPET.</summary>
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
            if (IsTableValid(xsdt, GetSignature("XSDT")))
            {
                root = xsdt;
                isXsdt = true;
            }
        }

        if (root == null)
        {
            byte* rsdt = (byte*)(ulong)(*(uint*)(rsdp + 16));
            if (IsTableValid(rsdt, GetSignature("RSDT"))) root = rsdt;
        }

        if (root == null) return false;

        Root = root;
        IsRootXsdt = isXsdt;
        TableCount = (*(uint*)(root + 4) - 36) / (isXsdt ? 8u : 4u);
        IsReady = true;

        uint sFadt = GetSignature("FACP"), sMadt = GetSignature("APIC"), sMcfg = GetSignature("MCFG"), sHpet = GetSignature("HPET");
        for (uint i = 0; i < TableCount; i++)
        {
            byte* table = GetTable(i);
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
        if (Hpet != null) HpetAddress = *(ulong*)(Hpet + 44);
        return true;
    }

    private static void ParseFadt()
    {
        uint len = *(uint*)(Fadt + 4);
        if (len >= 80) PowerManagementTimerPort = *(uint*)(Fadt + 76);
        if (Fadt[8] >= 2 && len >= 111)
        {
            IapcBootArch = *(ushort*)(Fadt + 109);
            HasBootArch = true;
        }
    }

    private static void ParseMadt()
    {
        uint len = *(uint*)(Madt + 4);
        LapicAddress = *(uint*)(Madt + 36);
        byte* p = Madt + 44;
        byte* end = Madt + len;

        while (p + 2 <= end)
        {
            byte type = p[0], entryLen = p[1];
            if (entryLen < 2 || p + entryLen > end) break;

            if (type == 0) { if ((*(uint*)(p + 4) & 3) != 0) CpuCount++; }
            else if (type == 1) IoApicCount++;
            else if (type == 2) OverrideCount++;
            else if (type == 5) LapicAddress = *(ulong*)(p + 4);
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

    /// <summary>Returns the <paramref name="index"/>-th MADT subtable entry matching <paramref name="type"/>, or <c>null</c> if none exists.</summary>
    public static byte* GetMadtEntry(byte type, uint index)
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

    /// <summary>Returns the MMIO physical base address of the I/O APIC at <paramref name="index"/>.</summary>
    public static ulong GetIOApicAddress(uint index) { byte* p = GetMadtEntry(1, index); return p == null ? 0 : *(uint*)(p + 4); }
    /// <summary>Returns the Global System Interrupt base of the I/O APIC at <paramref name="index"/>.</summary>
    public static uint GetIOApicGsiBase(uint index) { byte* p = GetMadtEntry(1, index); return p == null ? 0 : *(uint*)(p + 8); }
    /// <summary>Returns the hardware APIC ID of the I/O APIC at <paramref name="index"/>.</summary>
    public static byte GetIOApicId(uint index) { byte* p = GetMadtEntry(1, index); return p == null ? (byte)0 : p[2]; }

    /// <summary>
    /// Resolves an ISA IRQ to its ACPI Global System Interrupt (GSI) and MADT polarity/trigger flags.
    /// </summary>
    /// <param name="irq">The ISA IRQ number (0-15).</param>
    /// <returns>The matching MADT interrupt-source override, or an identity route with zero flags if none exists.</returns>
    public static IrqRoute GetIrqRoute(byte irq)
    {
        for (uint i = 0; ; i++)
        {
            byte* entry = GetMadtEntry(2, i);
            if (entry == null)
            {
                break;
            }
            if (entry[3] == irq)
            {
                return new IrqRoute(*(uint*)(entry + 4), *(ushort*)(entry + 8));
            }
        }
        return new IrqRoute(irq, flags: 0);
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

    /// <summary>Prints a summary of discovered ACPI tables to the kernel console.</summary>
    public static void Dump()
    {
        if (!IsReady) { KernelConsole.Write("  no ACPI tables found\n"); return; }

        KernelConsole.Write("  RSDP  : "); KernelConsole.WriteHex((ulong)Rsdp);
        KernelConsole.Write("  rev "); KernelConsole.WriteDecimal(Revision);
        KernelConsole.Write("  OEM "); WriteAsciiChars(Rsdp + 9, 6); KernelConsole.Write("\n");
        KernelConsole.Write(IsRootXsdt ? "  XSDT  : " : "  RSDT  : "); KernelConsole.WriteHex((ulong)Root);
        KernelConsole.Write("  "); KernelConsole.WriteDecimal(TableCount); KernelConsole.Write(" tables\n");

        KernelConsole.Write("  tables: ");
        for (uint i = 0; i < TableCount; i++)
        {
            byte* t = GetTable(i);
            if (t == null) continue;
            WriteAsciiChars(t, 4); KernelConsole.Write(" ");
        }
        KernelConsole.Write("\n");

        if (Fadt != null)
        {
            KernelConsole.Write("  FADT  : rev "); KernelConsole.WriteDecimal(Fadt[8]);
            KernelConsole.Write(", PM timer port "); KernelConsole.WriteHex(PowerManagementTimerPort); KernelConsole.Write("\n");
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
            KernelConsole.Write("  MADT  : LAPIC "); KernelConsole.WriteHex(LapicAddress);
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
        if (HpetAddress != 0) KernelConsole.WriteHex(HpetAddress); else KernelConsole.Write("none");
        KernelConsole.Write("\n");
    }

    /// <summary>Prints MADT CPUs, I/O APICs, interrupt overrides, and NMIs to the kernel console.</summary>
    public static void DumpMadt()
    {
        if (Madt == null) { KernelConsole.Write("  no MADT\n"); return; }

        KernelConsole.Write("  LAPIC "); KernelConsole.WriteHex(LapicAddress);
        KernelConsole.Write("  dual 8259: "); KernelConsole.Write(YesNo((*(uint*)(Madt + 40) & 1) != 0)); KernelConsole.Write("\n");

        KernelConsole.Write("  cpus (apic id):");
        for (uint i = 0; ; i++)
        {
            byte* p = GetMadtEntry(0, i);
            if (p == null) break;
            if ((*(uint*)(p + 4) & 3) == 0) continue;
            KernelConsole.Write(" "); KernelConsole.WriteDecimal(p[3]);
        }
        for (uint i = 0; ; i++)
        {
            byte* p = GetMadtEntry(9, i);
            if (p == null) break;
            if ((*(uint*)(p + 8) & 3) == 0) continue;
            KernelConsole.Write(" x"); KernelConsole.WriteDecimal(*(uint*)(p + 4));
        }
        KernelConsole.Write("\n");

        for (uint i = 0; ; i++)
        {
            byte* p = GetMadtEntry(1, i);
            if (p == null) break;
            KernelConsole.Write("  ioapic id "); KernelConsole.WriteDecimal(p[2]);
            KernelConsole.Write(" at "); KernelConsole.WriteHex(*(uint*)(p + 4));
            KernelConsole.Write(" gsi base "); KernelConsole.WriteDecimal(*(uint*)(p + 8)); KernelConsole.Write("\n");
        }
        for (uint i = 0; ; i++)
        {
            byte* p = GetMadtEntry(2, i);
            if (p == null) break;
            KernelConsole.Write("  override irq "); KernelConsole.WriteDecimal(p[3]);
            KernelConsole.Write(" -> gsi "); KernelConsole.WriteDecimal(*(uint*)(p + 4));
            KernelConsole.Write(" flags "); KernelConsole.WriteHex(*(ushort*)(p + 8)); KernelConsole.Write("\n");
        }
        for (uint i = 0; ; i++)
        {
            byte* p = GetMadtEntry(4, i);
            if (p == null) break;
            KernelConsole.Write("  nmi cpu "); KernelConsole.WriteHex(p[2]);
            KernelConsole.Write(" lint "); KernelConsole.WriteDecimal(p[5]); KernelConsole.Write("\n");
        }
    }
}
