#if !USERDISK
// Fat.Dir.cs - directory traversal, LFN/8.3 naming, path lookup, and directory slot management.

static unsafe partial class Fat
{
    // ------------------------------------------------------------ naming helpers

    static byte Low(byte c) => (c >= (byte)'A' && c <= (byte)'Z') ? (byte)(c + 32) : c;

    static bool NameEq(byte* a, byte* b, int n)
    {
        for (int i = 0; i < n; i++)
            if (a[i] == 0 || Low(a[i]) != Low(b[i]))
                return false;
        return a[n] == 0;
    }

    static byte Sum(byte* e)
    {
        byte s = 0;
        for (int i = 0; i < 11; i++)
            s = (byte)((((s & 1) != 0) ? 0x80 : 0) + (s >> 1) + e[i]);
        return s;
    }

    // One long-file-name entry (attr 0x0F). Stored last-piece-first before the 8.3 entry.
    static void LfnPart(byte* e)
    {
        uint ord = e[0];
        if ((ord & 0x40) != 0)
        {
            lfnCount = ord & 0x3F;
            lfnSum = e[13];
            lfnOk = lfnCount >= 1 && lfnCount <= 20;
            for (int i = 0; i < 272; i++)
                lfn[i] = 0;
        }
        if (!lfnOk || e[13] != lfnSum) { lfnOk = false; return; }

        uint idx = ord & 0x3F;
        if (idx < 1 || idx > lfnCount) { lfnOk = false; return; }

        byte* d = lfn + (idx - 1) * 13;
        for (int k = 0; k < 13; k++)
        {
            int off = k < 5 ? 1 + k * 2 : (k < 11 ? 14 + (k - 5) * 2 : 28 + (k - 11) * 2);
            uint lo = e[off], hi = e[off + 1];
            if (lo == 0xFF && hi == 0xFF) d[k] = 0;
            else d[k] = hi != 0 ? (byte)'?' : (byte)lo;
        }
    }

    // Populates nm from assembled LFN (if checksum matches) or from the 8.3 name.
    static void BuildName(byte* e)
    {
        if (lfnOk && Sum(e) == lfnSum)
        {
            int n = 0;
            while (n < 260 && lfn[n] != 0) { nm[n] = lfn[n]; n++; }
            nm[n] = 0;
            lfnOk = false;
            return;
        }
        lfnOk = false;

        byte flags = e[12];              // NT: bit 3 lowercase base, bit 4 lowercase extension
        int p = 0;
        int bl = 8;
        while (bl > 0 && e[bl - 1] == ' ') bl--;
        for (int i = 0; i < bl; i++)
        {
            byte c = e[i];
            if (i == 0 && c == 0x05) c = 0xE5;
            nm[p++] = (flags & 8) != 0 ? Low(c) : c;
        }
        int el = 3;
        while (el > 0 && e[8 + el - 1] == ' ') el--;
        if (el > 0)
        {
            nm[p++] = (byte)'.';
            for (int i = 0; i < el; i++)
            {
                byte c = e[8 + i];
                nm[p++] = (flags & 16) != 0 ? Low(c) : c;
            }
        }
        nm[p] = 0;
    }

    static bool ValidName(byte* s, int n)
    {
        if (n < 1 || n > 255) return false;
        if (s[n - 1] == (byte)'.' || s[n - 1] == (byte)' ') return false;
        for (int i = 0; i < n; i++)
        {
            byte c = s[i];
            if (c < 32 || c >= 127) return false;
            if (c == (byte)'"' || c == (byte)'*' || c == (byte)'/' || c == (byte)':' || c == (byte)'<' ||
                c == (byte)'>' || c == (byte)'?' || c == (byte)'\\' || c == (byte)'|') return false;
        }
        return true;
    }

    static byte ShortChar(byte c)
    {
        if (c >= (byte)'a' && c <= (byte)'z') return (byte)(c - 32);
        if ((c >= (byte)'A' && c <= (byte)'Z') || (c >= (byte)'0' && c <= (byte)'9')) return c;
        if (c == (byte)'$' || c == (byte)'%' || c == (byte)'\'' || c == (byte)'-' || c == (byte)'_' || c == (byte)'@' ||
            c == (byte)'~' || c == (byte)'!' || c == (byte)'(' || c == (byte)')' || c == (byte)'{' || c == (byte)'}' ||
            c == (byte)'^' || c == (byte)'#' || c == (byte)'&') return c;
        return (byte)'_';
    }

    /// <summary>
    /// Helper function that converts a long file name into an 8.3 format name, which is the traditional filename format used in FAT file systems. 
    /// It takes a pointer to the original name, its length, and outputs the 11-byte 8.3 name and the NT flags indicating case sensitivity.
    /// The function returns true if the conversion is successful and false if the name cannot be represented in 8.3 format.
    /// </summary>
    /// <param name="name"></param>
    /// <param name="n"></param>
    /// <param name="n11"></param>
    /// <param name="nt"></param>
    /// <returns></returns>
    static bool Make83(byte* name, int n, byte* n11, byte* nt)
    {
        int dot = -1;
        for (int i = n - 1; i >= 0; i--)
            if (name[i] == (byte)'.') { dot = i; break; }

        int bl = dot < 0 ? n : dot;
        int el = dot < 0 ? 0 : n - dot - 1;
        if (bl < 1 || bl > 8 || el > 3) return false;

        for (int i = 0; i < 11; i++) n11[i] = (byte)' ';
        bool lowB = false, upB = false, lowE = false, upE = false;

        for (int i = 0; i < n; i++)
        {
            if (i == dot) continue;
            byte c = name[i];
            bool inExt = dot >= 0 && i > dot;
            if (c == (byte)'.' || c == (byte)' ') return false;
            if (c >= (byte)'a' && c <= (byte)'z') { if (inExt) lowE = true; else lowB = true; c = (byte)(c - 32); }
            else if (c >= (byte)'A' && c <= (byte)'Z') { if (inExt) upE = true; else upB = true; }
            if (ShortChar(c) != c) return false;
            int pos = inExt ? 8 + (i - dot - 1) : i;
            n11[pos] = c;
        }
        if ((lowB && upB) || (lowE && upE)) return false;
        *nt = (byte)((lowB ? 0x08 : 0) | (lowE ? 0x10 : 0));
        return true;
    }

    static bool ShortTaken(uint dir, byte* n11)
    {
        uint per = ClusterBytes / 32, c = dir, hops = 0;
        while (c >= 2 && hops++ < 0x100000)
        {
            if (!ReadCluster(c)) { Err = 3; return false; }
            for (uint i = 0; i < per; i++)
            {
                byte* e = cbuf + i * 32;
                if (e[0] == 0) return false;
                if (e[0] == 0xE5 || e[11] == 0x0F || (e[11] & 0x08) != 0) continue;
                bool same = true;
                for (int k = 0; k < 11; k++)
                    if (e[k] != n11[k]) { same = false; break; }
                if (same) return true;
            }
            c = Next(c);
        }
        return false;
    }

    /// <summary>
    /// Generates a unique 11-byte 8.3 short alias (e.g. "ALONGF~1TXT") for a long file name
    /// in directory <paramref name="dir"/>.
    /// </summary>
    static bool MakeShort(uint dir, byte* name, int n, byte* n11)
    {
        int start = 0;
        while (start < n && (name[start] == (byte)'.' || name[start] == (byte)' '))
            start++;

        int dot = -1;
        for (int i = n - 1; i >= start; i--)
        {
            if (name[i] == (byte)'.') { dot = i; break; }
        }
        int baseEnd = (dot < 0) ? n : dot;

        byte* base6 = stackalloc byte[8];
        byte* ext3 = stackalloc byte[4];
        byte* digits = stackalloc byte[8];
        int baseLen = 0, extLen = 0;

        for (int i = start; i < baseEnd && baseLen < 6; i++)
        {
            byte c = name[i];
            if (c == (byte)'.' || c == (byte)' ') continue;
            base6[baseLen++] = ShortChar(c);
        }
        if (baseLen == 0)
            base6[baseLen++] = (byte)'_';

        if (dot >= 0)
        {
            for (int i = dot + 1; i < n && extLen < 3; i++)
            {
                if (name[i] == (byte)' ') continue;
                ext3[extLen++] = ShortChar(name[i]);
            }
        }

        // Try suffixes ~1, ~2, ... ~9999 until we find an unused 8.3 name in this directory.
        for (uint attempt = 1; attempt < 10000; attempt++)
        {
            int digitCount = 0;
            uint v = attempt;
            while (v != 0)
            {
                digits[digitCount++] = (byte)('0' + (int)(v % 10));
                v /= 10;
            }

            int keepBase = 8 - 1 - digitCount;
            if (keepBase > baseLen) keepBase = baseLen;

            for (int i = 0; i < 11; i++) n11[i] = (byte)' ';
            for (int i = 0; i < keepBase; i++) n11[i] = base6[i];
            n11[keepBase] = (byte)'~';
            for (int i = 0; i < digitCount; i++) n11[keepBase + 1 + i] = digits[digitCount - 1 - i];
            for (int i = 0; i < extLen; i++) n11[8 + i] = ext3[i];

            Err = 0;
            if (!ShortTaken(dir, n11))
                return Err != 3;
        }

        Err = 15;
        return false;
    }

    static void BuildLfn(byte* e, byte* name, int nlen, uint ord, bool last, byte sum)
    {
        Heap.Fill(e, 0, 32);
        e[0] = (byte)(ord | (last ? 0x40u : 0u));
        e[11] = 0x0F;
        e[13] = sum;
        int baseIdx = (int)(ord - 1) * 13;

        for (int k = 0; k < 13; k++)
        {
            int off = k < 5 ? 1 + k * 2 : (k < 11 ? 14 + (k - 5) * 2 : 28 + (k - 11) * 2);
            int ci = baseIdx + k;
            uint ch = ci < nlen ? (uint)name[ci] : (ci == nlen ? 0u : 0xFFFFu);
            e[off] = (byte)ch;
            e[off + 1] = (byte)(ch >> 8);
        }
    }

    static void BuildShort(byte* e, byte* n11, byte nt, byte attr, uint clu, uint size)
    {
        Heap.Fill(e, 0, 32);
        for (int i = 0; i < 11; i++) e[i] = n11[i];
        e[11] = attr;
        e[12] = nt;
        *(ushort*)(e + 16) = 0x21;       // 1980-01-01 (no RTC yet)
        *(ushort*)(e + 18) = 0x21;
        *(ushort*)(e + 24) = 0x21;
        *(ushort*)(e + 20) = (ushort)(clu >> 16);
        *(ushort*)(e + 26) = (ushort)clu;
        *(uint*)(e + 28) = size;
    }

    static bool PutEntry(uint c, uint idx, byte* e)
    {
        if (!ReadCluster(c)) { Err = 3; return false; }
        Heap.Copy(cbuf + idx * 32, e, 32);
        return StoreRange(c, idx * 32, 32);
    }

    // Finds n consecutive free directory slots, growing the directory with a zeroed cluster if needed.
    static bool FindFree(uint dir, uint n, uint* sClu, uint* sIdx)
    {
        uint per = ClusterBytes / 32, c = dir, run = 0, hops = 0;
        bool end = false;
        while (true)
        {
            if (c < 2 || hops++ > 0x100000) { Err = 18; return false; }
            if (!ReadCluster(c)) { Err = 3; return false; }
            for (uint i = 0; i < per; i++)
            {
                byte f = cbuf[i * 32];
                if (f == 0) end = true;
                if (end || f == 0xE5)
                {
                    sClu[run] = c; sIdx[run] = i; run++;
                    if (run == n) return true;
                }
                else run = 0;
            }
            Err = 0;
            uint nx = Next(c);
            if (nx == 0)
            {
                if (Err == 3) return false;
                nx = AllocCluster();
                if (nx == 0) return false;
                if (!ZeroCluster(nx)) return false;
                if (!FatSet(c, nx)) return false;
            }
            c = nx;
        }
    }

    // 1 = empty (only "." and ".."), 0 = has entries, negative = Rings.E* error.
    static int DirEmpty(uint dir)
    {
        uint per = ClusterBytes / 32, c = dir, hops = 0;
        while (c >= 2 && hops++ < 0x100000)
        {
            if (!ReadCluster(c)) return Rings.EIo;
            for (uint i = 0; i < per; i++)
            {
                byte* e = cbuf + i * 32;
                if (e[0] == 0) return 1;
                if (e[0] == 0xE5 || e[11] == 0x0F || (e[11] & 0x08) != 0) continue;
                if (e[0] == (byte)'.' && (e[1] == (byte)' ' || (e[1] == (byte)'.' && e[2] == (byte)' '))) continue;
                return 0;
            }
            c = Next(c);
        }
        return 1;
    }

    static bool SplitLast(char* path, int len, int* k, int* nlen)
    {
        int end = len;
        while (end > 0 && (path[end - 1] == '/' || path[end - 1] == '\\')) end--;
        int s = end;
        while (s > 0 && path[s - 1] != '/' && path[s - 1] != '\\') s--;
        *k = s;
        *nlen = end - s;
        return end - s > 0 && end - s <= 255;
    }

    static int ParentOf(uint dirStart, char* path, int k, uint* pd)
    {
        FatEnt parent = default;
        Err = 0;
        if (!LookupFrom(dirStart < 2 ? RootCluster : dirStart, path, k, &parent))
            return Err == 3 ? Rings.EIo : Rings.ENoEnt;
        if ((parent.Attr & 0x10) == 0) return Rings.EType;
        *pd = parent.Cluster < 2 ? RootCluster : parent.Cluster;
        return 0;
    }

    // ------------------------------------------------------------ directory scan & lookup

    // list = true: print every entry. list = false: find `want`, fill *res, and record locBuf for unlink.
    static bool Scan(uint dir, byte* want, int wantLen, FatEnt* res, bool list)
    {
        lfnOk = false;
        uint gen0 = Gen;
        uint c = dir;
        uint hops = 0;
        uint per = ClusterBytes / 32;
        uint shown = 0;
        locN = 0;

        while (c >= 2 && hops++ < 0x100000)
        {
            if (!ReadCluster(c)) { Err = 3; return false; }

            for (uint i = 0; i < per; i++)
            {
                byte* e = cbuf + i * 32;
                byte first = e[0];
                if (first == 0) return false;
                if (first == 0xE5) { lfnOk = false; locN = 0; continue; }

                byte attr = e[11];
                if (attr == 0x0F)
                {
                    if ((first & 0x40) != 0) locN = 0;
                    LfnPart(e);
                    if (locN < 21) { locBuf[locN] = c; locBuf[22 + locN] = i; locN++; }
                    continue;
                }
                if ((attr & 0x08) != 0) { lfnOk = false; locN = 0; continue; }

                BuildName(e);
                uint cl = ((uint)(*(ushort*)(e + 20)) << 16) | *(ushort*)(e + 26);
                uint size = *(uint*)(e + 28);

                if (list)
                {
                    if (nm[0] == (byte)'.' && (nm[1] == 0 || (nm[1] == (byte)'.' && nm[2] == 0))) continue;

                    if ((attr & 0x10) != 0) Efi.Print("  <DIR>         ");
                    else
                    {
                        Efi.Print("  ");
                        for (int k = Nvme.Digits(size); k < 12; k++) Efi.Print(" ");
                        Efi.PrintDec(size);
                        Efi.Print("  ");
                    }
                    Nvme.PrintAscii(nm);
                    Efi.Print("\n");

                    shown++;
                    if (shown % 22 == 0)
                    {
                        // Release FatMutex while waiting on keyboard so the ring worker doesn't stall.
                        Mutex* fm = Locks.FatMutex();
                        Mutex.Release(fm);
                        Efi.Print("  -- press a key --");
                        Efi.WaitKey();
                        Efi.Print("\r                  \r");
                        Mutex.Acquire(fm);
                        if (!Mounted || Gen != gen0) { Err = 11; return false; }
                        if (!ReadCluster(c)) { Err = 3; return false; }
                    }
                }
                else if (NameEq(nm, want, wantLen))
                {
                    res->Cluster = cl;
                    res->Size = size;
                    res->Attr = attr;
                    res->DirClu = c;
                    res->DirIdx = i;
                    if (locN < 22) { locBuf[locN] = c; locBuf[22 + locN] = i; locN++; }
                    return true;
                }
                locN = 0;
            }
            c = Next(c);
        }
        return false;
    }

    static bool LookupLocked(char* path, int len, FatEnt* res) => LookupFrom(RootCluster, path, len, res);

    static bool LookupFrom(uint start, char* path, int len, FatEnt* res)
    {
        Err = 0;
        if (!Mounted) return Fail(1);

        res->Cluster = start;
        res->Size = 0;
        res->Attr = 0x10;
        res->DirClu = 0;
        res->DirIdx = 0xFFFF;

        byte* comp = stackalloc byte[264];
        int i = 0;
        while (true)
        {
            while (i < len && (path[i] == '/' || path[i] == '\\')) i++;
            if (i >= len) return true;

            int n = 0;
            while (i < len && path[i] != '/' && path[i] != '\\' && n < 255) { comp[n++] = (byte)path[i]; i++; }
            comp[n] = 0;

            if ((res->Attr & 0x10) == 0) return Fail(9);
            uint dir = res->Cluster < 2 ? RootCluster : res->Cluster;

            FatEnt t = default;
            if (!Scan(dir, comp, n, &t, false))
            {
                if (Err == 0) Err = 8;
                return false;
            }
            res->Cluster = t.Cluster;
            res->Size = t.Size;
            res->Attr = t.Attr;
            res->DirClu = t.DirClu;
            res->DirIdx = t.DirIdx;
        }
    }

    static bool HasDot(char* path, int len)
    {
        int i = 0;
        while (i < len)
        {
            while (i < len && (path[i] == '/' || path[i] == '\\')) i++;
            int s = i;
            while (i < len && path[i] != '/' && path[i] != '\\') i++;
            int n = i - s;
            if (n == 1 && path[s] == '.') return true;
            if (n == 2 && path[s] == '.' && path[s + 1] == '.') return true;
        }
        return false;
    }

    // ------------------------------------------------------------ public directory API

    public static void List(uint cluster)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        if (Mounted) Scan(cluster < 2 ? RootCluster : cluster, null, 0, null, true);
        Mutex.Release(m);
    }

    public static bool Lookup(char* path, int len, FatEnt* res)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        bool r = LookupLocked(path, len, res);
        Mutex.Release(m);
        return r;
    }

    public static int Open(char* path, int len, FatEnt* res, uint* gen)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        int r;
        if (!Mounted) r = Rings.ENoVol;
        else if (!LookupLocked(path, len, res)) r = Err == 3 ? Rings.EIo : Rings.ENoEnt;
        else
        {
            if ((res->Attr & 0x10) != 0 && res->Cluster < 2) res->Cluster = RootCluster;
            *gen = Gen;
            r = 0;
        }
        Mutex.Release(m);
        return r;
    }

    public static int OpenAt(uint dirGen, uint dirStart, char* path, int len, FatEnt* res, uint* gen)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        int r;
        if (!Mounted) r = Rings.ENoVol;
        else if (dirGen != Gen) r = Rings.EBadObj;
        else if (HasDot(path, len)) r = Rings.EInval;
        else if (!LookupFrom(dirStart < 2 ? RootCluster : dirStart, path, len, res)) r = Err == 3 ? Rings.EIo : Rings.ENoEnt;
        else
        {
            if ((res->Attr & 0x10) != 0 && res->Cluster < 2) res->Cluster = RootCluster;
            *gen = Gen;
            r = 0;
        }
        Mutex.Release(m);
        return r;
    }

    // Directory cursor for a handle. Fills rec (272 bytes): { size u32, attr u32, nameLen u32, name[] }.
    public static int DirNext(uint gen, uint start, uint* cur, uint* curIdx, uint* pos, byte* rec)
    {
        Mutex* m = Locks.FatMutex();
        Mutex.Acquire(m);
        int r = DirNextLocked(gen, start, cur, curIdx, pos, rec);
        Mutex.Release(m);
        return r;
    }

    static int DirNextLocked(uint gen, uint start, uint* cur, uint* curIdx, uint* pos, byte* rec)
    {
        if (!Mounted || gen != Gen) return Rings.EBadObj;
        Err = 0;
        uint per = ClusterBytes / 32;
        lfnOk = false;

        while (true)
        {
            uint p = *pos;
            uint idx = p / per;
            uint c = start, i = 0;
            if (*cur >= 2 && *curIdx <= idx) { c = *cur; i = *curIdx; }
            if (c < 2) return 0;

            while (i < idx)
            {
                c = Next(c);
                if (c == 0) return Err == 3 ? Rings.EIo : 0;
                i++;
            }
            *cur = c; *curIdx = i;
            if (!ReadCluster(c)) return Rings.EIo;

            byte* e = cbuf + (p % per) * 32;
            byte first = e[0];
            if (first == 0) return 0;
            *pos = p + 1;
            if (first == 0xE5) { lfnOk = false; continue; }

            byte attr = e[11];
            if (attr == 0x0F) { LfnPart(e); continue; }
            if ((attr & 0x08) != 0) { lfnOk = false; continue; }

            BuildName(e);
            if (nm[0] == (byte)'.' && (nm[1] == 0 || (nm[1] == (byte)'.' && nm[2] == 0))) continue;

            uint k = 0;
            while (k < 255 && nm[k] != 0) { rec[12 + k] = nm[k]; k++; }
            rec[12 + k] = 0;
            *(uint*)rec = *(uint*)(e + 28);
            *(uint*)(rec + 4) = attr;
            *(uint*)(rec + 8) = k;
            return 1;
        }
    }
}
#endif
