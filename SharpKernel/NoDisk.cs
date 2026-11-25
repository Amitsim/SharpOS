#if USERDISK
// NoDisk.cs - 4c cut-over: the kernel without a disk driver. Compiled ONLY with  -d USERDISK.
// Gives the rest of the kernel the few members it references from Nvme, Gpt and Fat, all "no volume".
// The real Nvme.cs, Gpt.cs and Fat*.cs are wrapped in #if !USERDISK.

unsafe struct FatEnt
{
    public uint Cluster, Size, Attr, DirClu, DirIdx;
}

static unsafe class Nvme
{
    public static bool Ready;
    public static uint PciId, Bus, Dev, Fn;
    public static bool Busy => false;
    public static void Tick() { }
    public static void OnIrq() { }
    public static bool Init(uint index) => false;
    public static bool ReadBytes(ulong off, ulong len, byte* dst) => false;
    public static string ErrText() => "no disk driver in this kernel (USERDISK build)";
}

static unsafe class Gpt
{
    public static bool Valid;
    public static uint Entries;
    public static bool Load() => false;
    public static byte* Entry(uint i) => null;
    public static bool IsUsed(byte* e) => false;
}

static unsafe class Fat
{
    public static bool Mounted;
    public static uint Gen, Epoch;

    public static bool Mount(uint part) => false;
    public static int Open(char* path, int len, FatEnt* res, uint* gen) => Rings.ENoVol;
    public static int OpenAt(uint dirGen, uint dirStart, char* path, int len, FatEnt* res, uint* gen) => Rings.ENoVol;
    public static int ReadAt(uint gen, uint start, uint size, uint* cur, uint* curIdx, uint off, byte* dst, uint n) => Rings.ENoVol;
    public static int DirNext(uint gen, uint start, uint* cur, uint* curIdx, uint* pos, byte* rec) => Rings.ENoVol;
    public static int CreateAt(uint dirGen, uint dirStart, char* path, int len, bool isDir, FatEnt* res, uint* gen) => Rings.ENoVol;
    public static int WriteAt(uint gen, uint dirClu, uint idx, uint off, byte* src, uint n, uint* hStart, uint* hSize, uint* cur, uint* curIdx) => Rings.ENoVol;
    public static int TruncateAt(uint gen, uint dirClu, uint idx, uint newSize, uint* hStart, uint* hSize, uint* cur, uint* curIdx) => Rings.ENoVol;
    public static int UnlinkAt(uint dirGen, uint dirStart, char* path, int len, bool wantDir) => Rings.ENoVol;
    public static bool Revalidate(uint gen, uint dirClu, uint idx, uint start, bool isDir, uint* size, uint* newStart) => false;
}
#endif