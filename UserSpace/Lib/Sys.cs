using System;
using System.Runtime.InteropServices;

namespace UserSpace;

public static unsafe class Sys
{
    static uint sqTail, cqHead;

    public static int Argc;
    public static byte** Argv;
    public static uint NHandles;

    public static int Call(uint op, ulong a0 = 0, ulong a1 = 0, ulong a2 = 0, ulong a3 = 0, ulong a4 = 0, ulong a5 = 0)
    {
        unchecked
        {
            uint* h = (uint*)Abi.RingVa;
            Sqe* s = (Sqe*)(Abi.RingVa + 0x1000) + (sqTail & 63);
            s->Op = op; s->Flags = 0; s->UserData = sqTail;
            s->A0 = a0; s->A1 = a1; s->A2 = a2; s->A3 = a3; s->A4 = a4; s->A5 = a5;
            sqTail++;
            h[1] = sqTail;
            ((delegate* unmanaged<ulong, ulong>)(Abi.StubVa + 0x10))(0x101); // doorbell + wait
            Cqe* c = (Cqe*)(Abi.RingVa + 0x100) + (cqHead & 127);
            int r = c->Result;
            cqHead++;
            h[2] = cqHead;
            return r;
        }
    }

    public static void InitArgs()
    {
        unchecked
        {
            ulong sp = *(ulong*)Abi.StartBlockVa;
            if (sp == 0) return;
            ulong* w = (ulong*)sp;
            Argc = (int)w[0];
            Argv = (byte**)(w + 1);
            ulong* aux = w + 1 + Argc + 2;
            for (; aux[0] != 0; aux += 2)
            {
                if (aux[0] == 0x100) NHandles = (uint)aux[1];
            }
        }
    }

    public static int Write(void* p, int n) => Call(Abi.OpWrite, (ulong)p, (ulong)n);

    public static void Print(byte* s)
    {
        unchecked
        {
            int n = 0;
            while (s[n] != 0) n++;
            if (n > 0) Write(s, n);
        }
    }

    public static void Print(string s)
    {
        unchecked
        {
            byte* b = stackalloc byte[s.Length + 1];
            for (int i = 0; i < s.Length; i++) b[i] = (byte)s[i];
            b[s.Length] = 0;
            Print(b);
        }
    }

    public static void PrintI(long v)
    {
        unchecked
        {
            byte* b = stackalloc byte[24];
            int p = 23;
            b[p] = 0;
            bool neg = v < 0;
            ulong u = neg ? (ulong)(-v) : (ulong)v;
            if (u == 0) b[--p] = (byte)'0';
            while (u > 0) { b[--p] = (byte)('0' + (u % 10)); u /= 10; }
            if (neg) b[--p] = (byte)'-';
            Print(b + p);
        }
    }

    public static void Exit(ulong code)
    {
        Call(Abi.OpExit, code);
        while (true) { }
    }

    public static int Sleep(ulong ms) => Call(Abi.OpSleep, ms);
    public static int OpenAt(int dir, byte* path, int len) => Call(Abi.OpOpenAt, (ulong)dir, (ulong)path, (ulong)len);
    public static int Read(int h, void* buf, int len) => Call(Abi.OpRead, (ulong)h, (ulong)buf, (ulong)len);
    public static int Close(int h) => Call(Abi.OpClose, (ulong)h);
    public static int ReadDir(int h, uint* rec) => Call(Abi.OpReadDir, (ulong)h, (ulong)rec);
    public static int ChanWait(int h) => Call(Abi.OpChanWait, (ulong)h);
    public static int ChanRecv(int h, uint* rec) => Call(Abi.OpChanRecv, (ulong)h, (ulong)rec);
    public static int HandleInfo(int h, uint* rec) => Call(Abi.OpHandleInfo, (ulong)h, (ulong)rec);
    public static int InputOpen() => Call(Abi.OpInputOpen);
    public static int Clear() => Call(Abi.OpClear);
    public static int Wait(int ph) => Call(Abi.OpWait, (ulong)ph);
    public static int Kill(int ph) => Call(Abi.OpKill, (ulong)ph);
    public static int Spawn(int file, byte* args, int alen, SpawnH* hl, int hn, ulong quota)
        => Call(Abi.OpSpawn, (ulong)file, (ulong)args, (ulong)alen, (ulong)hl, (ulong)hn, quota);


    [UnmanagedCallersOnly(EntryPoint = "SystemNative_Abort")]
    public static void SystemNative_Abort()
    {
        *(byte*)0 = 0;
        while (true) { }
    }

    [UnmanagedCallersOnly(EntryPoint = "SystemNative_Malloc")]
    public static void* SystemNative_Malloc(nuint size)
    {
        *(byte*)0 = 0;
        return null;
    }

    [UnmanagedCallersOnly(EntryPoint = "memset")]
    public static void* Memset(void* dst, int c, nuint n)
    {
        byte* d = (byte*)dst;
        byte val = (byte)c;
        while (n > 0) { *d++ = val; n--; }
        return dst;
    }

    [UnmanagedCallersOnly(EntryPoint = "memcpy")]
    public static void* Memcpy(void* dst, void* src, nuint n)
    {
        byte* d = (byte*)dst;
        byte* s = (byte*)src;
        while (n > 0) { *d++ = *s++; n--; }
        return dst;
    }

    [UnmanagedCallersOnly(EntryPoint = "memmove")]
    public static void* Memmove(void* dst, void* src, nuint n)
    {
        byte* d = (byte*)dst;
        byte* s = (byte*)src;
        if (d < s)
        {
            while (n > 0) { *d++ = *s++; n--; }
        }
        else
        {
            while (n > 0) { n--; d[n] = s[n]; }
        }
        return dst;
    }
}