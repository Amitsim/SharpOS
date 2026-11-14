// Gpt.cs - step 8: read-only GPT parser on top of Nvme.ReadBytes.
//
// Reads the primary header at LBA 1 and the entry array it points to. CRCs are checked and
// reported but a mismatch does not stop the listing (the backup header is not used yet).
// Partition numbers shown to the user are GPT slot + 1, and are what 'fatls'/'fatcat' take.

static unsafe class Gpt
{
    public static bool Valid, HeaderCrcOk, ArrayCrcOk;
    public static uint Err;
    public static uint Entries, EntrySize, Used;
    public static ulong FirstUsable, LastUsable, EntriesLba;

    static ulong dg0, dg1;                 // disk GUID
    static byte* table;                    // entry array (Heap)

    public static string ErrText()
    {
        uint e = Err;
        if (e == 1) return "NVMe not ready (run 'nvme')";
        if (e == 2) return "disk read failed";
        if (e == 3) return "no GPT signature at LBA 1";
        if (e == 4) return "GPT header size implausible";
        if (e == 5) return "GPT entry table implausible";
        if (e == 6) return "out of memory";
        return "unknown error";
    }

    static uint Crc32(byte* p, ulong n)
    {
        uint c = 0xFFFFFFFF;
        for (ulong i = 0; i < n; i++)
        {
            c ^= p[i];
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
        }
        return ~c;
    }

    public static bool Load()
    {
        Valid = false; Used = 0; Err = 0;
        if (!Nvme.Ready) { Err = 1; return false; }

        byte* h = stackalloc byte[512];
        if (!Nvme.ReadBytes((ulong)Nvme.LbaSize, 512, h)) { Err = 2; return false; }

        if (*(ulong*)h != 0x5452415020494645UL) { Err = 3; return false; }       // "EFI PART"
        uint hs = *(uint*)(h + 12);
        if (hs < 92 || hs > 512) { Err = 4; return false; }

        uint crc = *(uint*)(h + 16);
        *(uint*)(h + 16) = 0;
        HeaderCrcOk = Crc32(h, hs) == crc;
        *(uint*)(h + 16) = crc;

        FirstUsable = *(ulong*)(h + 40);
        LastUsable = *(ulong*)(h + 48);
        dg0 = *(ulong*)(h + 56);
        dg1 = *(ulong*)(h + 64);
        EntriesLba = *(ulong*)(h + 72);
        uint num = *(uint*)(h + 80);
        uint esz = *(uint*)(h + 84);
        if (num == 0 || num > 1024 || esz < 128 || esz > 512 || (esz & 7) != 0) { Err = 5; return false; }

        ulong total = (ulong)num * esz;
        if (table != null) { Heap.Free(table); table = null; }
        table = (byte*)Heap.Alloc(total);
        if (table == null) { Err = 6; return false; }
        if (!Nvme.ReadBytes(EntriesLba * Nvme.LbaSize, total, table)) { Err = 2; return false; }

        ArrayCrcOk = Crc32(table, total) == *(uint*)(h + 88);
        Entries = num;
        EntrySize = esz;
        for (uint i = 0; i < num; i++)
            if (IsUsed(table + (ulong)i * esz)) Used++;

        Valid = true;
        return true;
    }

    // Entry for slot i (0-based) or null.
    public static byte* Entry(uint i)
    {
        if (!Valid || i >= Entries) return null;
        return table + (ulong)i * EntrySize;
    }

    public static bool IsUsed(byte* e) => *(ulong*)e != 0 || *(ulong*)(e + 8) != 0;
    public static ulong First(byte* e) => *(ulong*)(e + 32);
    public static ulong Last(byte* e) => *(ulong*)(e + 40);

    static string TypeName(byte* g)
    {
        uint d1 = *(uint*)g;
        if (d1 == 0xC12A7328) return "EFI System";
        if (d1 == 0xE3C9E316) return "MS reserved";
        if (d1 == 0xEBD0A0A2) return "MS basic data";
        if (d1 == 0xDE94BBA4) return "Windows RE";
        if (d1 == 0x0FC63DAF) return "Linux fs";
        if (d1 == 0x0657FD6D) return "Linux swap";
        if (d1 == 0xE6D6D379) return "Linux LVM";
        return "";
    }

    static void Pad(int have, int want)
    {
        for (int i = have; i < want; i++) Efi.Print(" ");
    }

    // GUIDs are stored mixed-endian: first three fields little-endian, the rest as bytes.
    public static void PrintGuid(byte* g)
    {
        Pci.HexN(*(uint*)g, 8); Efi.Print("-");
        Pci.HexN(*(ushort*)(g + 4), 4); Efi.Print("-");
        Pci.HexN(*(ushort*)(g + 6), 4); Efi.Print("-");
        Pci.HexN(g[8], 2); Pci.HexN(g[9], 2); Efi.Print("-");
        for (int i = 10; i < 16; i++) Pci.HexN(g[i], 2);
    }

    static void PrintName(byte* e)
    {
        char* b = stackalloc char[40];
        uint max = (EntrySize - 56) / 2;
        if (max > 36) max = 36;
        uint n = 0;
        while (n < max)
        {
            uint ch = *(ushort*)(e + 56 + n * 2);
            if (ch == 0) break;
            b[n] = (ch >= 32 && ch < 127) ? (char)ch : '?';
            n++;
        }
        b[n] = '\0';
        Efi.PrintRaw(b);
    }

    public static void Dump()
    {
        if (!Valid) { Efi.Print("  no GPT: "); Efi.Print(ErrText()); Efi.Print("\n"); return; }

        byte* g = stackalloc byte[16];
        *(ulong*)g = dg0; *(ulong*)(g + 8) = dg1;
        Efi.Print("  disk guid : "); PrintGuid(g); Efi.Print("\n");
        Efi.Print("  usable    : lba "); Efi.PrintHex(FirstUsable); Efi.Print(" - "); Efi.PrintHex(LastUsable); Efi.Print("\n");
        Efi.Print("  crc       : header "); Efi.Print(HeaderCrcOk ? "ok" : "BAD");
        Efi.Print(", table "); Efi.Print(ArrayCrcOk ? "ok" : "BAD");
        Efi.Print("   ("); Efi.PrintDec(Used); Efi.Print(" of "); Efi.PrintDec(Entries); Efi.Print(" slots used)\n");
        Efi.Print("  #   type            size        first lba           name\n");

        for (uint i = 0; i < Entries; i++)
        {
            byte* e = Entry(i);
            if (!IsUsed(e)) continue;

            Efi.Print("  "); Efi.PrintDec(i + 1); Pad(Nvme.Digits(i + 1), 4);

            string tn = TypeName(e);
            if (tn.Length == 0) { Pci.HexN(*(uint*)e, 8); Pad(8, 16); }
            else { Efi.Print(tn); Pad(tn.Length, 16); }

            ulong bytes = (Last(e) - First(e) + 1) * Nvme.LbaSize;
            int w = Nvme.PrintSize(bytes);
            Pad(w, 12);

            Efi.PrintHex(First(e)); Efi.Print("  ");
            PrintName(e);
            Efi.Print("\n");
        }
    }
}
