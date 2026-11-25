unsafe struct EfiSimpleFileSystem
{
    public ulong Revision;
    public delegate* unmanaged<EfiSimpleFileSystem*, EfiFile**, ulong> OpenVolume;
}

unsafe struct EfiFile
{
    public ulong Revision;
    public delegate* unmanaged<EfiFile*, EfiFile**, char*, ulong, ulong, ulong> Open;
    public delegate* unmanaged<EfiFile*, ulong> Close;
    public void* Delete;
    public delegate* unmanaged<EfiFile*, ulong*, void*, ulong> Read;
    public void* Write;
    public delegate* unmanaged<EfiFile*, ulong*, ulong> GetPosition;
    public delegate* unmanaged<EfiFile*, ulong, ulong> SetPosition;
}

static unsafe class Initrd
{
    public const uint RamGen = 0xFFFFFFFFu;
    public static bool Ready;
    public static uint Count;
    public static ulong Size;
    static byte* img;

    public static bool Load()
    {
        EfiBootServices* bs = Efi.ST->BootServices;
        EfiGuid g = new EfiGuid(0x964E5B22, 0x6459, 0x11D2, 0x8E, 0x39, 0x00, 0xA0, 0xC9, 0x69, 0x72, 0x3B);
        ulong n = 0;
        void** hs = null;
        if (EfiStatus.IsError(bs->LocateHandleBuffer(EfiLocateSearchType.ByProtocol, &g, null, &n, &hs))) return false;

        bool ok = false;
        for (ulong i = 0; i < n && !ok; i++) ok = FromVolume(bs, hs[i], &g);
        bs->FreePool(hs);
        return ok;
    }

    static bool FromVolume(EfiBootServices* bs, void* handle, EfiGuid* g)
    {
        EfiSimpleFileSystem* fs = null;
        if (EfiStatus.IsError(bs->HandleProtocol(handle, g, (void**)&fs)) || fs == null) return false;
        EfiFile* root = null;
        if (EfiStatus.IsError(fs->OpenVolume(fs, &root)) || root == null) return false;

        char* name = stackalloc char[16];
        string s = "\\initrd.bin";
        for (int i = 0; i < s.Length; i++) name[i] = s[i];
        name[s.Length] = '\0';

        EfiFile* f = null;
        ulong st = root->Open(root, &f, name, 1, 0);
        root->Close(root);
        if (EfiStatus.IsError(st) || f == null) return false;

        ulong sz = 0;
        f->SetPosition(f, 0xFFFFFFFFFFFFFFFFUL);
        f->GetPosition(f, &sz);
        f->SetPosition(f, 0);

        bool ok = false;
        if (sz >= 16 && sz < (256UL << 20))
        {
            ulong pages = (sz + 4095) / 4096, addr = 0;
            if (!EfiStatus.IsError(bs->AllocatePages(EfiAllocateType.AnyPages, EfiMemoryType.LoaderData, pages, &addr)))
            {
                byte* p = (byte*)addr;
                ulong got = 0;
                ok = true;
                while (got < sz)
                {
                    ulong req = sz - got;
                    if (req > (1UL << 20)) req = 1UL << 20;
                    if (EfiStatus.IsError(f->Read(f, &req, p + got)) || req == 0) { ok = false; break; }
                    got += req;
                }
                if (ok && !Parse(p, sz)) ok = false;
                if (!ok) bs->FreePages(addr, pages);
            }
        }
        f->Close(f);
        return ok;
    }

    static bool Parse(byte* p, ulong sz)
    {
        if (*(uint*)p != 0x44524B53u) return false;
        uint n = *(uint*)(p + 4);
        if (n == 0 || n > 64 || 16UL + (ulong)n * 64 > sz) return false;
        for (uint i = 0; i < n; i++)
        {
            byte* e = p + 16 + i * 64;
            uint off = *(uint*)(e + 56), len = *(uint*)(e + 60);
            if (e[55] != 0 || off > sz || len > sz - off) return false;
        }
        img = p; Size = sz; Count = n; Ready = true;
        return true;
    }

    static int Find(char* name, int len)
    {
        if (!Ready || len <= 0 || len > 55) return -1;
        for (uint i = 0; i < Count; i++)
        {
            byte* e = img + 16 + i * 64;
            int k = 0;
            while (k < len && e[k] != 0 && e[k] == (byte)name[k]) k++;
            if (k == len && e[k] == 0) return (int)i;
        }
        return -1;
    }

    public static void FillRoot(Handle* h)
    {
        h->Rights = Right.Read | Right.Lookup | Right.Transfer;
        h->Gen = RamGen; h->Side = 0; h->Pad = 0;
        h->Start = 0; h->Cur = 0; h->CurIdx = 0; h->Size = 0; h->Pos = 0;
        h->Kind = HandleKind.Dir;
    }

    static void FillFile(Handle* h, uint i, Right rights)
    {
        byte* e = img + 16 + i * 64;
        h->Rights = rights & (Right.Read | Right.Transfer);
        h->Gen = RamGen; h->Side = 0; h->Pad = 0;
        h->Start = *(uint*)(e + 56);
        h->Size = *(uint*)(e + 60);
        h->Cur = 0; h->CurIdx = 0; h->Pos = 0;
        h->Kind = HandleKind.File;
    }

    public static bool OpenName(string name, Handle* h)
    {
        char* c = stackalloc char[64];
        int n = name.Length < 63 ? name.Length : 63;
        for (int i = 0; i < n; i++) c[i] = name[i];
        int idx = Find(c, n);
        if (idx < 0) return false;
        FillFile(h, (uint)idx, Right.Read | Right.Transfer);
        return true;
    }

    public static int OpenAt(char* path, int len, Handle* h, Right rights)
    {
        while (len > 0 && (path[0] == '/' || path[0] == '\\')) { path++; len--; }
        if (len == 0) { FillRoot(h); h->Rights &= rights; return 0; }
        for (int i = 0; i < len; i++)
            if (path[i] == '/' || path[i] == '\\') return Rings.ENoEnt;
        if ((len == 1 && path[0] == '.') || (len == 2 && path[0] == '.' && path[1] == '.')) return Rings.EInval;
        int idx = Find(path, len);
        if (idx < 0) return Rings.ENoEnt;
        FillFile(h, (uint)idx, rights);
        return 0;
    }

    public static int ReadAt(uint start, uint size, uint pos, byte* dst, uint n)
    {
        if (pos >= size || n == 0) return 0;
        if (n > size - pos) n = size - pos;
        Heap.Copy(dst, img + start + pos, n);
        return (int)n;
    }

    public static int DirNext(Handle* h, byte* rec)
    {
        uint i = h->Pos;
        if (!Ready || i >= Count) return 0;
        byte* e = img + 16 + i * 64;
        uint k = 0;
        while (k < 55 && e[k] != 0) { rec[12 + k] = e[k]; k++; }
        rec[12 + k] = 0;
        *(uint*)rec = *(uint*)(e + 60);
        *(uint*)(rec + 4) = 0x20;
        *(uint*)(rec + 8) = k;
        h->Pos = i + 1;
        return 1;
    }
}